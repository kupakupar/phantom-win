using System.Globalization;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Geometry;
using PhantomWin.Contracts.Geometry;

namespace PhantomWin.Worker;

/// <summary>
/// 受控 Chromium CDP 浏览器 DOM 探针与原子执行脚本模板集合（Single Source of Truth）：
/// 完整承载跨 Shadow DOM 深度命中、安全标签聚合、无副作用预检与单回合原子点击/输入脚本。
/// </summary>
internal static class BrowserDomScripts
{
    private const string SharedDomHelpersJs = """
        const INTERACTIVE_DESCENDANT_SELECTOR = 'button,a,input,select,textarea,summary,option,label,[role="button"],[role="link"],[role="menuitem"],[role="checkbox"],[role="radio"],[role="switch"],[role="tab"],[tabindex]:not([tabindex="-1"]),[onclick]';
        const MAX_SHADOW_LABEL_DEPTH = 8;
        const MAX_ANCESTOR_HOPS = 64;
        function deepHitResult(x, y) {
          let cur = document.elementFromPoint(x, y);
          let guard = 0;
          let truncated = false;
          while (cur && cur.shadowRoot && guard < 32) {
            guard++;
            const inner = cur.shadowRoot.elementFromPoint(x, y);
            if (!inner || inner === cur) break;
            cur = inner;
          }
          if (cur && cur.shadowRoot && guard >= 32) truncated = true;
          return { el: cur, truncated };
        }
        function deepHit(x, y) {
          return deepHitResult(x, y).el;
        }
        function deepActiveElement() {
          let a = document.activeElement;
          let guard = 0;
          while (a && a.shadowRoot && a.shadowRoot.activeElement && guard++ < 32) {
            a = a.shadowRoot.activeElement;
          }
          return a;
        }
        function nextCrossShadowParent(node) {
          if (!node) return null;
          if (node.assignedSlot) return node.assignedSlot;
          if (node.parentElement) return node.parentElement;
          if (node.parentNode && node.parentNode.nodeType === 1) return node.parentNode;
          const root = node.getRootNode ? node.getRootNode() : null;
          return (root && root.host) ? root.host : null;
        }
        function collectCrossShadowEnclosingNodes(el, selector, includeSelf) {
          const matched = [];
          const visited = new Set();
          let cur = includeSelf ? el : nextCrossShadowParent(el);
          let hops = 0;
          let truncated = false;
          while (cur && cur.nodeType === 1) {
            if (visited.has(cur) || hops++ >= MAX_ANCESTOR_HOPS) {
              truncated = true;
              break;
            }
            visited.add(cur);
            if ((!selector || (cur.matches && cur.matches(selector))) && (includeSelf || cur !== el)) {
              matched.push(cur);
            }
            cur = nextCrossShadowParent(cur);
          }
          return { nodes: matched, truncated };
        }
        function countEnclosingShadowDepth(el) {
          let cur = el;
          const roots = new Set();
          const visited = new Set();
          let guard = 0;
          while (cur && cur.nodeType === 1) {
            if (visited.has(cur) || guard++ >= MAX_ANCESTOR_HOPS) return MAX_SHADOW_LABEL_DEPTH + 1;
            visited.add(cur);
            const root = cur.getRootNode ? cur.getRootNode() : null;
            if (root && root.host) {
              roots.add(root);
              if (roots.size > MAX_SHADOW_LABEL_DEPTH) return roots.size;
            }
            cur = nextCrossShadowParent(cur);
          }
          return roots.size;
        }
        function isDescendantOrSelf(ancestor, node) {
          if (!ancestor || !node) return false;
          let cur = node;
          const visited = new Set();
          let guard = 0;
          while (cur && guard++ < MAX_ANCESTOR_HOPS) {
            if (cur === ancestor) return true;
            if (visited.has(cur)) break;
            visited.add(cur);
            cur = nextCrossShadowParent(cur);
          }
          return false;
        }
        function isNodeOrAncestorDisabled(hit, stopAncestor) {
          let cur = hit;
          const visited = new Set();
          let guard = 0;
          while (cur && cur.nodeType === 1 && guard++ < MAX_ANCESTOR_HOPS) {
            if (cur.disabled || (cur.getAttribute && cur.getAttribute('aria-disabled') === 'true')) {
              return true;
            }
            if (stopAncestor && cur === stopAncestor) break;
            if (visited.has(cur)) break;
            visited.add(cur);
            cur = nextCrossShadowParent(cur);
          }
          return false;
        }
        function resolveLabelControlFromNodes(nodes, depth, visited) {
          if (!nodes || depth >= 32) return null;
          const seen = visited || new Set();
          for (const node of nodes) {
            if (!node || node.nodeType !== 1 || seen.has(node)) continue;
            seen.add(node);
            const t = (node.tagName || '').toUpperCase();
            const ty = (node.getAttribute && node.getAttribute('type') || '').toLowerCase();
            if ((t === 'INPUT' && ty !== 'hidden') || t === 'TEXTAREA' || t === 'SELECT') return node;
            if (t === 'SLOT' && typeof node.assignedNodes === 'function') {
              const inner = resolveLabelControlFromNodes(node.assignedNodes({ flatten: false }), depth + 1, seen);
              if (inner) return inner;
            }
            if (node.querySelectorAll) {
              for (const d of node.querySelectorAll('input,textarea,select')) {
                const dtype = (d.getAttribute('type') || '').toLowerCase();
                if ((d.tagName || '').toUpperCase() === 'INPUT' && dtype === 'hidden') continue;
                return d;
              }
              for (const slotEl of node.querySelectorAll('slot')) {
                if (typeof slotEl.assignedNodes === 'function') {
                  const inner = resolveLabelControlFromNodes(slotEl.assignedNodes({ flatten: false }), depth + 1, seen);
                  if (inner) return inner;
                }
              }
            }
          }
          return null;
        }
        function resolveLabelControl(labelEl) {
          if (!labelEl) return null;
          if (labelEl.control) return labelEl.control;
          const forId = labelEl.getAttribute && labelEl.getAttribute('for');
          const rootNode = labelEl.getRootNode ? labelEl.getRootNode() : document;
          if (forId) {
            return (rootNode && rootNode.getElementById ? rootNode.getElementById(forId) : document.getElementById(forId)) || null;
          }
          if (!labelEl.querySelectorAll) return null;
          for (const d of labelEl.querySelectorAll('input,textarea,select')) {
            const dtype = (d.getAttribute('type') || '').toLowerCase();
            if ((d.tagName || '').toUpperCase() === 'INPUT' && dtype === 'hidden') continue;
            return d;
          }
          for (const slotEl of labelEl.querySelectorAll('slot')) {
            if (typeof slotEl.assignedNodes === 'function') {
              const inner = resolveLabelControlFromNodes(slotEl.assignedNodes({ flatten: false }), 1, new Set());
              if (inner) return inner;
            }
          }
          return null;
        }
        function hasPasswordInNodeTree(node, depth, visited) {
          if (!node || depth >= 32) return depth >= 32;
          if (node.nodeType !== 1) return false;
          const seen = visited || new Map();
          const prevDepth = seen.get(node);
          if (prevDepth !== undefined && prevDepth >= depth) return false;
          seen.set(node, depth);
          const t = (node.tagName || '').toUpperCase();
          const ty = (node.getAttribute && node.getAttribute('type') || '').toLowerCase();
          if (t === 'INPUT' && ty === 'password') return true;
          if (node.querySelector && node.querySelector('input[type="password"]')) return true;
          if (t === 'SLOT' && typeof node.assignedNodes === 'function') {
            for (const assigned of node.assignedNodes({ flatten: false })) {
              if (hasPasswordInNodeTree(assigned, depth + 1, seen)) return true;
            }
          }
          if (node.querySelectorAll) {
            for (const el of node.querySelectorAll('*')) {
              const et = (el.tagName || '').toUpperCase();
              if (et === 'SLOT' && typeof el.assignedNodes === 'function') {
                for (const assigned of el.assignedNodes({ flatten: false })) {
                  if (hasPasswordInNodeTree(assigned, depth + 1, seen)) return true;
                }
              }
              if (el.shadowRoot && hasPasswordInShadow(el.shadowRoot, depth + 1, seen)) return true;
            }
          }
          if (node.shadowRoot && hasPasswordInShadow(node.shadowRoot, depth + 1, seen)) return true;
          return false;
        }
        function hasPasswordInShadow(root, depth, visited) {
          if (!root || depth >= 32) return depth >= 32;
          const seen = visited || new Map();
          const prevDepth = seen.get(root);
          if (prevDepth !== undefined && prevDepth >= depth) return false;
          seen.set(root, depth);
          if (root.querySelector && root.querySelector('input[type="password"]')) return true;
          if (root.querySelectorAll) {
            for (const el of root.querySelectorAll('*')) {
              const et = (el.tagName || '').toUpperCase();
              if (et === 'SLOT' && typeof el.assignedNodes === 'function') {
                for (const assigned of el.assignedNodes({ flatten: false })) {
                  if (hasPasswordInNodeTree(assigned, depth + 1, seen)) return true;
                }
              }
              if (el.shadowRoot && hasPasswordInShadow(el.shadowRoot, depth + 1, seen)) return true;
            }
          }
          return false;
        }
        function isPwdNode(el, depth, visited) {
          if (!el) return false;
          const d = depth || 0;
          if (d >= 32) return true;
          const seen = visited || new Set();
          if (seen.has(el)) return false;
          seen.add(el);
          if (hasPasswordInNodeTree(el, d, new Map())) return true;
          const tag = (el.tagName || '').toUpperCase();
          const type = (el.getAttribute && el.getAttribute('type') || '').toLowerCase();
          if (tag === 'INPUT' && type === 'password') return true;
          if (tag === 'LABEL') {
            if (el.control && isPwdNode(el.control, d + 1, seen)) return true;
            const forId = el.getAttribute('for');
            const rootNode = el.getRootNode ? el.getRootNode() : document;
            const forCtrl = forId ? (rootNode && rootNode.getElementById ? rootNode.getElementById(forId) : document.getElementById(forId)) : null;
            if (forCtrl && isPwdNode(forCtrl, d + 1, seen)) return true;
            if (el.querySelectorAll) {
              for (const desc of el.querySelectorAll('input,textarea,select')) {
                if (isPwdNode(desc, d + 1, seen)) return true;
              }
              for (const slotEl of el.querySelectorAll('slot')) {
                if (typeof slotEl.assignedNodes === 'function') {
                  for (const assigned of slotEl.assignedNodes({ flatten: false })) {
                    if (hasPasswordInNodeTree(assigned, d + 1, new Map())) return true;
                  }
                }
              }
            }
          }
          if (tag === 'SLOT' && typeof el.assignedNodes === 'function') {
            for (const assigned of el.assignedNodes({ flatten: false })) {
              if (hasPasswordInNodeTree(assigned, d + 1, new Map())) return true;
            }
          }
          const outerLabelScan = collectCrossShadowEnclosingNodes(el, 'label', false);
          if (outerLabelScan.truncated) return true;
          for (const outerLabel of outerLabelScan.nodes) {
            if (isPwdNode(outerLabel, d + 1, seen)) return true;
          }
          if (el.shadowRoot && hasPasswordInShadow(el.shadowRoot, d + 1, new Map())) return true;
          return false;
        }
        function resolveEditableTarget(el) {
          if (!el) return false;
          if (el.readOnly || (el.getAttribute && (el.hasAttribute('readonly') || el.getAttribute('aria-readonly') === 'true'))) {
            return false;
          }
          const tag = (el.tagName || '').toUpperCase();
          const type = (el.getAttribute && el.getAttribute('type') || '').toLowerCase();
          if (tag === 'TEXTAREA' || el.isContentEditable) return true;
          if (tag === 'INPUT' && !['button','submit','reset','checkbox','radio','file','image','hidden'].includes(type)) return true;
          if (tag === 'LABEL') {
            const ctrl = resolveLabelControl(el);
            if (ctrl) return resolveEditableTarget(ctrl);
          }
          return false;
        }
        function normalizeLabelText(v) {
          return typeof v === 'string' ? v.replace(/\s+/g, ' ').trim() : '';
        }
        function collectNodeSubtreeLabels(node, push, depth, state, visited) {
          if (!node) return;
          if (depth > MAX_SHADOW_LABEL_DEPTH) {
            if (state) state.truncated = true;
            return;
          }
          if (node.nodeType === 1 && countEnclosingShadowDepth(node) > MAX_SHADOW_LABEL_DEPTH) {
            if (state) state.truncated = true;
            return;
          }
          if (node.nodeType === 3) {
            push(node.nodeValue);
            return;
          }
          if (node.nodeType !== 1) return;
          const seen = visited || new Map();
          const prevDepth = seen.get(node);
          if (prevDepth !== undefined && prevDepth >= depth) return;
          seen.set(node, depth);
          const t = (node.tagName || '').toUpperCase();
          if (t === 'STYLE' || t === 'SCRIPT' || t === 'NOSCRIPT' || t === 'TEMPLATE') return;
          if (node.getAttribute) {
            push(node.getAttribute('aria-label'));
            push(node.getAttribute('title'));
            push(node.getAttribute('alt'));
            push(node.getAttribute('placeholder'));
          }
          if (t === 'SLOT' && typeof node.assignedNodes === 'function') {
            for (const assigned of node.assignedNodes({ flatten: false })) {
              collectNodeSubtreeLabels(assigned, push, depth + 1, state, seen);
            }
          }
          for (const childNode of node.childNodes) {
            collectNodeSubtreeLabels(childNode, push, depth, state, seen);
          }
          if (node.shadowRoot) {
            collectShadowLabelParts(node.shadowRoot, push, depth + 1, state, seen);
          }
        }
        function collectShadowLabelParts(shadow, push, depth, state, visited) {
          if (!shadow) return;
          if (depth > MAX_SHADOW_LABEL_DEPTH) {
            if (state) state.truncated = true;
            return;
          }
          const seen = visited || new Map();
          const prevDepth = seen.get(shadow);
          if (prevDepth !== undefined && prevDepth >= depth) return;
          seen.set(shadow, depth);
          for (const childNode of shadow.childNodes) {
            collectNodeSubtreeLabels(childNode, push, depth, state, seen);
          }
        }
        function collectLabelPartsWithMeta(el) {
          if (!el) return { text: '', shadowTruncated: false };
          const parts = [];
          const seen = new Set();
          const baseDepth = countEnclosingShadowDepth(el);
          const downDepth = baseDepth + 1;
          const state = { truncated: baseDepth > MAX_SHADOW_LABEL_DEPTH };
          const push = v => {
            const s = normalizeLabelText(v);
            if (s.length > 0 && !seen.has(s)) {
              seen.add(s);
              parts.push(s);
            }
          };
          push(typeof el.innerText === 'string' ? el.innerText : el.textContent);
          push(el.getAttribute && el.getAttribute('aria-label'));
          push(el.getAttribute && el.getAttribute('title'));
          push(el.getAttribute && el.getAttribute('alt'));
          push(el.getAttribute && el.getAttribute('placeholder'));
          const rootNode = el.getRootNode ? el.getRootNode() : document;
          const labelledBy = el.getAttribute && el.getAttribute('aria-labelledby');
          if (labelledBy) {
            for (const refId of labelledBy.split(/\s+/)) {
              const target = refId && (rootNode && rootNode.getElementById ? rootNode.getElementById(refId) : document.getElementById(refId));
              if (target) push(target.innerText || target.textContent);
            }
          }
          if (el.labels && el.labels.length > 0) {
            for (const lbl of el.labels) push(lbl.innerText || lbl.textContent);
          } else if (el.id && rootNode && rootNode.querySelectorAll) {
            for (const lbl of rootNode.querySelectorAll('label[for]')) {
              if (lbl.getAttribute('for') === el.id) push(lbl.innerText || lbl.textContent);
            }
          }
          const parentLabels = collectCrossShadowEnclosingNodes(el, 'label', false);
          if (parentLabels.truncated) state.truncated = true;
          for (const parentLbl of parentLabels.nodes) {
            push(parentLbl.innerText || parentLbl.textContent);
            push(parentLbl.getAttribute && parentLbl.getAttribute('aria-label'));
            push(parentLbl.getAttribute && parentLbl.getAttribute('title'));
          }
          const subtreeVisited = new Map();
          if ((el.tagName || '').toUpperCase() === 'SLOT' && typeof el.assignedNodes === 'function') {
            for (const assigned of el.assignedNodes({ flatten: false })) {
              collectNodeSubtreeLabels(assigned, push, downDepth, state, subtreeVisited);
            }
          }
          if (el.querySelectorAll) {
            for (const desc of el.querySelectorAll('[aria-label],[title],[alt],[placeholder]')) {
              push(desc.getAttribute('aria-label'));
              push(desc.getAttribute('title'));
              push(desc.getAttribute('alt'));
              push(desc.getAttribute('placeholder'));
            }
            for (const desc of el.querySelectorAll('*')) {
              if ((desc.tagName || '').toUpperCase() === 'SLOT' && typeof desc.assignedNodes === 'function') {
                for (const assigned of desc.assignedNodes({ flatten: false })) {
                  collectNodeSubtreeLabels(assigned, push, downDepth, state, subtreeVisited);
                }
              }
              if (desc.shadowRoot) {
                collectShadowLabelParts(desc.shadowRoot, push, downDepth, state, subtreeVisited);
              }
            }
          }
          if (el.shadowRoot) {
            collectShadowLabelParts(el.shadowRoot, push, downDepth, state, subtreeVisited);
          }
          return { text: parts.join(' '), shadowTruncated: state.truncated };
        }
        function collectLabelParts(el) {
          return collectLabelPartsWithMeta(el).text;
        }
        function computeDomPath(el) {
          const segs = [];
          let cur = el;
          let guard = 0;
          while (cur && cur.nodeType === 1 && guard++ < 12) {
            const t = (cur.tagName || '').toLowerCase();
            const id = cur.id ? '#' + cur.id : '';
            let idx = 0;
            let sib = cur.previousElementSibling;
            while (sib) { idx++; sib = sib.previousElementSibling; }
            segs.push(`${t}${id}[${idx}]`);
            cur = nextCrossShadowParent(cur);
          }
          return segs.reverse().join('/');
        }
        function buildSingleElementIdentityPart(node) {
          if (!node) return null;
          const tag = (node.tagName || '').toUpperCase();
          const domId = String(node.id || '');
          const attrName = (node.getAttribute && node.getAttribute('name')) || '';
          const attrType = (node.getAttribute && node.getAttribute('type') || '').toLowerCase();
          const attrRole = (node.getAttribute && node.getAttribute('role')) || '';
          const labelMeta = collectLabelPartsWithMeta(node);
          if (labelMeta.shadowTruncated) return null;
          const domPath = computeDomPath(node);
          return [tag, domId, attrName, attrType, attrRole, labelMeta.text, domPath];
        }
        function buildTargetIdentityTuple(el, centerHitEl) {
          if (!el || !el.isConnected) return null;
          const basePart = buildSingleElementIdentityPart(el);
          if (!basePart) return null;
          const tag = (el.tagName || '').toUpperCase();
          let ctrlPart = null;
          if (tag === 'LABEL') {
            const ctrl = resolveLabelControl(el);
            if (ctrl && ctrl.isConnected) {
              ctrlPart = buildSingleElementIdentityPart(ctrl);
              if (!ctrlPart) return null;
            } else {
              ctrlPart = 'MISSING';
            }
          }
          const ownerScan = collectCrossShadowEnclosingNodes(el, INTERACTIVE_DESCENDANT_SELECTOR, false);
          if (ownerScan.truncated) return null;
          const ownerParts = [];
          for (const owner of ownerScan.nodes) {
            if (owner.isConnected) {
              const ownerPart = buildSingleElementIdentityPart(owner);
              if (!ownerPart) return null;
              ownerParts.push(ownerPart);
            }
          }
          let hitPart = null;
          if (centerHitEl && centerHitEl.isConnected) {
            if (centerHitEl === el) {
              hitPart = 'SELF';
            } else {
              hitPart = buildSingleElementIdentityPart(centerHitEl);
              if (!hitPart) return null;
            }
          }
          return { el: basePart, ctrl: ctrlPart, owners: ownerParts, hit: hitPart };
        }
        function buildTargetIdentityKey(el, centerHitEl) {
          const tuple = buildTargetIdentityTuple(el, centerHitEl);
          return tuple ? JSON.stringify(tuple) : '';
        }
        function resolveIframeSrc(el) {
          if (!el) return '';
          if (el.hasAttribute && el.hasAttribute('srcdoc')) return 'about:srcdoc';
          const rawAttr = el.getAttribute ? (el.getAttribute('src') || '').trim() : '';
          if (!rawAttr || /^about:/i.test(rawAttr)) return rawAttr;
          return (el.src || rawAttr).trim();
        }
        function inspectCenterHit(el, r) {
          const cx = r.left + r.width / 2;
          const cy = r.top + r.height / 2;
          const hitObj = deepHitResult(cx, cy);
          const hit = hitObj.el;
          const hTag = (hit && hit.tagName || '').toUpperCase();
          const hitIsIframe = hTag === 'IFRAME' || hTag === 'FRAME';
          const hitIframeSrc = hitIsIframe ? resolveIframeSrc(hit) : '';
          const hitScan = hit ? collectCrossShadowEnclosingNodes(hit, INTERACTIVE_DESCENDANT_SELECTOR, true) : { nodes: [], truncated: false };
          const hitIsPwd = Boolean(hitObj.truncated || hitScan.truncated || isPwdNode(hit) || isPwdNode(el));
          const hitDisabled = Boolean(hit && isNodeOrAncestorDisabled(hit, el));
          const centerMatchesSelf = Boolean(hit && !hitObj.truncated && !hitScan.truncated && isDescendantOrSelf(el, hit));
          const allowedCtrl = ((el.tagName || '').toUpperCase() === 'LABEL') ? resolveLabelControl(el) : null;
          const hitDifferentInteractive = Boolean(
            hit &&
            hitScan.nodes.some(cand => cand !== el && cand !== allowedCtrl && isDescendantOrSelf(el, cand)));
          const hitMeta = (centerMatchesSelf && hit && hit !== el) ? collectLabelPartsWithMeta(hit) : { text: '', shadowTruncated: false };
          const hitShadowReason = `hit=${hit ? (hit.tagName + '#' + hit.id) : 'null'},obj=${hitObj.truncated},scan=${hitScan.truncated},meta=${hitMeta.shadowTruncated}`;
          return { cx, cy, hit, hitObj, hitIsIframe, hitIframeSrc, hitIsPwd, hitDisabled, centerMatchesSelf, hitDifferentInteractive, hitLabel: hitMeta.text, hitShadowTruncated: Boolean(hitObj.truncated || hitScan.truncated || hitMeta.shadowTruncated), hitShadowReason };
        }
        function inspectElementSnapshot(el, includeCenterHit) {
          if (!el || !el.isConnected) return { found: false };
          const tag = (el.tagName || '').toUpperCase();
          const attrType = (el.getAttribute && el.getAttribute('type') || '').toLowerCase();
          const isIframe = tag === 'IFRAME' || tag === 'FRAME';
          const iframeSrc = isIframe ? resolveIframeSrc(el) : '';
          const isPwd = isPwdNode(el);
          const disabled = Boolean(isNodeOrAncestorDisabled(el));
          const editable = resolveEditableTarget(el);
          const r = el.getBoundingClientRect();
          const labelParts = [];
          let shadowLabelTruncated = countEnclosingShadowDepth(el) > MAX_SHADOW_LABEL_DEPTH;
          let shadowReason = shadowLabelTruncated ? 'enclosing_depth' : '';
          const pushLbl = v => {
            const s = normalizeLabelText(v);
            if (s.length > 0 && !labelParts.includes(s)) labelParts.push(s);
          };
          const selfMeta = collectLabelPartsWithMeta(el);
          if (selfMeta.shadowTruncated) { shadowLabelTruncated = true; shadowReason += '|self'; }
          pushLbl(selfMeta.text);
          if (tag === 'LABEL') {
            const ctrl = resolveLabelControl(el);
            if (ctrl && ctrl.isConnected) {
              const ctrlMeta = collectLabelPartsWithMeta(ctrl);
              if (ctrlMeta.shadowTruncated) { shadowLabelTruncated = true; shadowReason += '|ctrl'; }
              pushLbl(ctrlMeta.text);
            }
          }
          const ownerScan = collectCrossShadowEnclosingNodes(el, INTERACTIVE_DESCENDANT_SELECTOR, false);
          if (ownerScan.truncated) { shadowLabelTruncated = true; shadowReason += '|owner_scan'; }
          for (const owner of ownerScan.nodes) {
            const ownerMeta = collectLabelPartsWithMeta(owner);
            if (ownerMeta.shadowTruncated) { shadowLabelTruncated = true; shadowReason += '|owner_meta'; }
            pushLbl(ownerMeta.text);
          }
          const inView = r.width > 0 && r.height > 0 && r.left >= 0 && r.top >= 0 && r.right <= window.innerWidth && r.bottom <= window.innerHeight;
          let centerChecked = false;
          let hitIsIframe = false;
          let hitIframeSrc = '';
          let hitIsPwd = false;
          let hitDisabled = false;
          let centerMatchesSelf = true;
          let hitDifferentInteractive = false;
          let centerHitForKey = null;
          if (includeCenterHit && inView && r.width > 0 && r.height > 0) {
            const hitInfo = inspectCenterHit(el, r);
            centerChecked = true;
            hitIsIframe = hitInfo.hitIsIframe;
            hitIframeSrc = hitInfo.hitIframeSrc;
            hitIsPwd = hitInfo.hitIsPwd;
            hitDisabled = hitInfo.hitDisabled;
            centerMatchesSelf = hitInfo.centerMatchesSelf;
            hitDifferentInteractive = hitInfo.hitDifferentInteractive;
            if (hitInfo.hitShadowTruncated) { shadowLabelTruncated = true; shadowReason += '|hit:' + hitInfo.hitShadowReason; }
            if (hitInfo.centerMatchesSelf && hitInfo.hitLabel) pushLbl(hitInfo.hitLabel);
            if (hitInfo.centerMatchesSelf && hitInfo.hit) {
              centerHitForKey = hitInfo.hit;
            }
          }
          if (shadowLabelTruncated) {
            return {
              found: true,
              isIframe,
              iframeSrc,
              isPwd,
              shadowTruncated: true,
              shadowReason,
              disabled,
              tag,
              domId: String(el.id || '')
            };
          }
          const fullLabel = labelParts.join(' ');
          if (fullLabel.length > 65536) {
            return {
              found: true,
              isIframe,
              iframeSrc,
              isPwd,
              disabled,
              labelOverflow: true,
              tag,
              domId: String(el.id || '')
            };
          }
          const label = fullLabel;
          const domId = String(el.id || '');
          const attrName = el.getAttribute && el.getAttribute('name') || '';
          const attrRole = el.getAttribute && el.getAttribute('role') || '';
          const domPath = computeDomPath(el);
          const identityKey = buildTargetIdentityKey(el, centerHitForKey);
          if (!identityKey) {
            return {
              found: true,
              isIframe,
              iframeSrc,
              isPwd,
              shadowTruncated: true,
              shadowReason: 'empty_identity_key',
              disabled,
              tag,
              domId
            };
          }
          const valuePreview = !isPwd && 'value' in el ? String(el.value || '').slice(0, 64) : '';
          return {
            found: true,
            isIframe,
            iframeSrc,
            isPwd,
            disabled,
            editable,
            tag,
            domId,
            attrName,
            attrType,
            attrRole,
            label,
            fullLabel,
            domPath,
            identityKey,
            width: Math.round(r.width),
            height: Math.round(r.height),
            needsScroll: !inView,
            valuePreview,
            centerChecked,
            hitIsIframe,
            hitIframeSrc,
            hitIsPwd,
            hitDisabled,
            centerMatchesSelf,
            hitDifferentInteractive
          };
        }
        """;

    internal static string BuildDeepHitNodeScript(CssPx cssPoint) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            (() => {
              {{SharedDomHelpersJs}}
              const hit = deepHit({{cssPoint.X}}, {{cssPoint.Y}});
              if (!hit || !hit.isConnected) return null;
              return hit;
            })()
            """);

    internal static string BuildDeepPointProbeScript(CssPx cssPoint)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            (() => {
              {{SharedDomHelpersJs}}
              const hit = deepHitResult({{cssPoint.X}}, {{cssPoint.Y}});
              const res = inspectElementSnapshot(hit.el, false);
              res.shadowTruncated = Boolean(res.shadowTruncated || hit.truncated);
              return JSON.stringify(res);
            })()
            """);
    }

    internal static string BuildPointSingleTurnAtomicClickScript(
        CssPx cssPoint,
        string expectedDocUrl,
        string expectedIdentityKey)
    {
        string docUrlLiteral = JsonSerializer.Serialize(expectedDocUrl);
        string identityLiteral = JsonSerializer.Serialize(expectedIdentityKey);
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            (() => {
              {{SharedDomHelpersJs}}
              const expectedDocUrl = {{docUrlLiteral}};
              const expectedIdentityKey = {{identityLiteral}};
              const curHref = String(window.location && window.location.href || '');
              if (expectedDocUrl && curHref !== expectedDocUrl) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'doc_mismatch' });
              }
              const hitObj = deepHitResult({{cssPoint.X}}, {{cssPoint.Y}});
              const hit = hitObj.el;
              if (!hit || !hit.isConnected) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'not_found' });
              }
              const hTag = (hit.tagName || '').toUpperCase();
              if (hTag === 'IFRAME' || hTag === 'FRAME') {
                const iframeSrc = resolveIframeSrc(hit);
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'iframe', iframeSrc });
              }
              if (hitObj.truncated || isPwdNode(hit)) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
              }
              if (isNodeOrAncestorDisabled(hit)) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'disabled' });
              }
              if (!expectedIdentityKey) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
              }
              const actualPointKey = buildTargetIdentityKey(hit, null);
              if (!actualPointKey) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
              }
              if (actualPointKey !== expectedIdentityKey) {
                return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
              }
              if (typeof HTMLElement !== 'undefined' && hit instanceof HTMLElement && typeof HTMLElement.prototype.click === 'function') {
                HTMLElement.prototype.click.call(hit);
              } else {
                hit.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true, view: window, clientX: {{cssPoint.X}}, clientY: {{cssPoint.Y}} }));
              }
              return JSON.stringify({ ok: true });
            })()
            """);
    }

    internal static string BuildSelectorSingleTurnAtomicClickScript(
        string selectorLiteral,
        string expectedDocUrl,
        string expectedIdentityKey)
    {
        string docUrlLiteral = JsonSerializer.Serialize(expectedDocUrl);
        string identityLiteral = JsonSerializer.Serialize(expectedIdentityKey);
        return $$"""
        (() => {
          {{SharedDomHelpersJs}}
          const expectedDocUrl = {{docUrlLiteral}};
          const expectedIdentityKey = {{identityLiteral}};
          const curHref = String(window.location && window.location.href || '');
          if (expectedDocUrl && curHref !== expectedDocUrl) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'doc_mismatch' });
          }
          const matches = document.querySelectorAll({{selectorLiteral}});
          if (!matches || matches.length === 0) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'not_found' });
          }
          if (matches.length > 1) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'ambiguous_selector', matchCount: matches.length });
          }
          const el = matches[0];
          if (!el || !el.isConnected) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'not_found' });
          }
          const tag = (el.tagName || '').toUpperCase();
          if (tag === 'IFRAME' || tag === 'FRAME') {
            const iframeSrc = resolveIframeSrc(el);
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'iframe', iframeSrc });
          }
          if (isPwdNode(el)) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
          }
          if (isNodeOrAncestorDisabled(el)) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'disabled' });
          }
          if (!expectedIdentityKey) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
          }
          let expectedTuple;
          try {
            expectedTuple = JSON.parse(expectedIdentityKey);
          } catch {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
          }
          if (!expectedTuple || typeof expectedTuple !== 'object' || !Array.isArray(expectedTuple.el)) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
          }
          const currentNoHitTuple = buildTargetIdentityTuple(el, null);
          if (!currentNoHitTuple) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
          }
          let r = el.getBoundingClientRect();
          let scrolled = false;
          const inView = r.width > 0 && r.height > 0 && r.left >= 0 && r.top >= 0 && r.right <= window.innerWidth && r.bottom <= window.innerHeight;
          let preHitInfo = null;
          if (inView) {
            preHitInfo = inspectCenterHit(el, r);
            if (preHitInfo.hitIsIframe) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'hit_iframe', iframeSrc: preHitInfo.hitIframeSrc });
            }
            if (preHitInfo.hitIsPwd || preHitInfo.hitShadowTruncated) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
            }
            if (preHitInfo.hitDisabled) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'hit_disabled' });
            }
            if (!preHitInfo.centerMatchesSelf || preHitInfo.hitDifferentInteractive) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'hit_ambiguous' });
            }
            const preFullKey = buildTargetIdentityKey(el, preHitInfo.hit);
            if (!preFullKey) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
            }
            if (preFullKey !== expectedIdentityKey) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
            }
          } else {
            if (JSON.stringify({ el: currentNoHitTuple.el, ctrl: currentNoHitTuple.ctrl, owners: currentNoHitTuple.owners }) !==
                JSON.stringify({ el: expectedTuple.el, ctrl: expectedTuple.ctrl, owners: expectedTuple.owners })) {
              return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
            }
            scrolled = true;
            el.scrollIntoView({ block: 'center', inline: 'center' });
            r = el.getBoundingClientRect();
          }
          const failStage = scrolled ? 'post_scroll' : 'pre';
          if (scrolled) {
            const hrefNow = String(window.location && window.location.href || '');
            if (expectedDocUrl && hrefNow !== expectedDocUrl) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'doc_mismatch' });
            }
            if (!el.isConnected) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'not_found' });
            }
            if (isPwdNode(el)) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'is_pwd' });
            }
            if (isNodeOrAncestorDisabled(el)) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'disabled' });
            }
          }
          if (r.width <= 0 || r.height <= 0) {
            return JSON.stringify({ ok: false, stage: failStage, reason: 'empty_rect' });
          }
          const hitInfo = scrolled ? inspectCenterHit(el, r) : preHitInfo;
          if (scrolled) {
            if (hitInfo.hitIsIframe) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'hit_iframe', iframeSrc: hitInfo.hitIframeSrc });
            }
            if (hitInfo.hitIsPwd || hitInfo.hitShadowTruncated) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'is_pwd' });
            }
            if (hitInfo.hitDisabled) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'hit_disabled' });
            }
            if (!hitInfo.centerMatchesSelf || hitInfo.hitDifferentInteractive) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'hit_ambiguous' });
            }
            const postFullKey = buildTargetIdentityKey(el, hitInfo.hit);
            if (!postFullKey) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'is_pwd' });
            }
            const postBaseKey = buildTargetIdentityKey(el, null);
            if (!postBaseKey) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'is_pwd' });
            }
            const postMatches = hitInfo.hit === el
              ? (postFullKey === expectedIdentityKey || (expectedTuple.hit === null && postBaseKey === expectedIdentityKey))
              : (postFullKey === expectedIdentityKey);
            if (!postMatches) {
              return JSON.stringify({ ok: false, stage: failStage, reason: 'identity_changed' });
            }
          }
          if (typeof HTMLElement !== 'undefined' && el instanceof HTMLElement && typeof HTMLElement.prototype.click === 'function') {
            HTMLElement.prototype.click.call(el);
          } else {
            const evtTarget = hitInfo.hit || el;
            evtTarget.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true, view: window, clientX: hitInfo.cx, clientY: hitInfo.cy }));
          }
          return JSON.stringify({ ok: true, scrolled });
        })()
        """;
    }

    internal static string BuildBoundAtomicSetTextScript() =>
        $$"""
        function(args) {
          {{SharedDomHelpersJs}}
          const argObj = (args && typeof args === 'object') ? args : { value: args };
          const newText = argObj.value;
          const expectedDocUrl = typeof argObj.expectedDocUrl === 'string' ? argObj.expectedDocUrl : '';
          const expectedIdentityKey = typeof argObj.expectedIdentityKey === 'string' ? argObj.expectedIdentityKey : '';
          const curHref = String(window.location && window.location.href || '');
          if (expectedDocUrl && curHref !== expectedDocUrl) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'doc_mismatch' });
          }
          if (!this || !this.isConnected) return JSON.stringify({ ok: false, stage: 'pre', reason: 'disconnected' });
          const target = ((this.tagName || '').toUpperCase() === 'LABEL') ? resolveLabelControl(this) : this;
          if (!target || !target.isConnected) return JSON.stringify({ ok: false, stage: 'pre', reason: 'disconnected' });
          if (isPwdNode(this) || isPwdNode(target)) return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
          if (isNodeOrAncestorDisabled(target) || isNodeOrAncestorDisabled(this)) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'disabled' });
          }
          if (!expectedIdentityKey) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
          }
          const preTextKey = buildTargetIdentityKey(this, null);
          if (!preTextKey) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'is_pwd' });
          }
          if (preTextKey !== expectedIdentityKey) {
            return JSON.stringify({ ok: false, stage: 'pre', reason: 'identity_changed' });
          }
          if (!resolveEditableTarget(target)) return JSON.stringify({ ok: false, stage: 'pre', reason: 'not_editable' });

          if (typeof target.focus === 'function') {
            target.focus({ preventScroll: true });
          }

          const hrefAfterFocus = String(window.location && window.location.href || '');
          if (expectedDocUrl && hrefAfterFocus !== expectedDocUrl) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'doc_mismatch' });
          }
          if (!this.isConnected) return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'disconnected' });
          const resolvedAfterFocus = ((this.tagName || '').toUpperCase() === 'LABEL') ? resolveLabelControl(this) : this;
          if (!resolvedAfterFocus || !resolvedAfterFocus.isConnected || resolvedAfterFocus !== target) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'focus_mismatch' });
          }
          if (isPwdNode(this) || isPwdNode(target)) return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'is_pwd' });
          if (isNodeOrAncestorDisabled(target) || isNodeOrAncestorDisabled(this)) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'disabled' });
          }
          const postFocusTextKey = buildTargetIdentityKey(this, null);
          if (!postFocusTextKey) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'is_pwd' });
          }
          if (postFocusTextKey !== expectedIdentityKey) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'identity_changed' });
          }
          if (!resolveEditableTarget(target)) return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'not_editable' });
          const activeBefore = deepActiveElement();
          if (!activeBefore || (activeBefore !== target && !target.contains(activeBefore))) {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'focus_mismatch' });
          }

          const valueStr = String(newText === undefined || newText === null ? '' : newText);
          const isNativeInputOrTextArea =
            (typeof HTMLInputElement !== 'undefined' && target instanceof HTMLInputElement) ||
            (typeof HTMLTextAreaElement !== 'undefined' && target instanceof HTMLTextAreaElement);
          if (isNativeInputOrTextArea) {
            const proto = target instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const desc = Object.getOwnPropertyDescriptor(proto, 'value');
            if (desc && desc.set) desc.set.call(target, valueStr);
            else target.value = valueStr;
          } else if (target.isContentEditable) {
            target.textContent = valueStr;
          } else {
            return JSON.stringify({ ok: false, stage: 'post_focus', reason: 'not_editable' });
          }

          try {
            target.dispatchEvent(new InputEvent('input', { bubbles: true, data: valueStr, inputType: 'insertText' }));
          } catch {
            target.dispatchEvent(new Event('input', { bubbles: true }));
          }
          target.dispatchEvent(new Event('change', { bubbles: true }));

          if (!this.isConnected || !target.isConnected) return JSON.stringify({ ok: false, stage: 'post', reason: 'disconnected' });
          if (isPwdNode(this) || isPwdNode(target)) return JSON.stringify({ ok: false, stage: 'post', reason: 'is_pwd' });
          const activeAfter = deepActiveElement();
          if (!activeAfter || (activeAfter !== target && !target.contains(activeAfter))) {
            return JSON.stringify({ ok: false, stage: 'post', reason: 'focus_mismatch' });
          }

          let actual = '';
          if (isNativeInputOrTextArea) {
            const proto = target instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const desc = Object.getOwnPropertyDescriptor(proto, 'value');
            actual = String(desc && desc.get ? desc.get.call(target) : target.value);
          } else {
            actual = target.textContent || '';
          }
          if (actual !== valueStr) return JSON.stringify({ ok: false, stage: 'post', reason: 'readback_mismatch', value: actual });
          return JSON.stringify({ ok: true, value: actual });
        }
        """;

    internal static string BuildSelectorInspectWithoutSideEffectScript(string selectorLiteral, bool includeCenterHit)
    {
        string centerFlag = includeCenterHit ? "true" : "false";
        return $$"""
        (() => {
          {{SharedDomHelpersJs}}
          const matches = document.querySelectorAll({{selectorLiteral}});
          if (!matches || matches.length === 0) return JSON.stringify({ found: false, matchCount: 0 });
          if (matches.length > 1) return JSON.stringify({ found: false, ambiguous: true, matchCount: matches.length });
          const snap = inspectElementSnapshot(matches[0], {{centerFlag}});
          snap.matchCount = 1;
          return JSON.stringify(snap);
        })()
        """;
    }

    internal static string BuildBoundElementInspectAndScrollCheckScript() =>
        $$"""
        function() {
          {{SharedDomHelpersJs}}
          return JSON.stringify(inspectElementSnapshot(this, false));
        }
        """;

    internal static string BuildBoundElementScrollAndReinspectScript() =>
        $$"""
        function() {
          {{SharedDomHelpersJs}}
          if (!this || !this.isConnected) return JSON.stringify({ found: false });
          this.scrollIntoView({ block: 'center', inline: 'center' });
          return JSON.stringify(inspectElementSnapshot(this, false));
        }
        """;
}
