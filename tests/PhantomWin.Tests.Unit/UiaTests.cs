using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Host.Supervision;
using PhantomWin.Uia;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed partial class UiaTests
{
    [Fact]
    public void SnapshotStore_EnforcesPerWindowAndGlobalLimitsAndInvalidatesCleanly()
    {
        var store = new SnapshotStore();

        WindowIdentity w1 = CreateSyntheticIdentity(hwnd: 0x1001, generation: 1);
        for (int i = 1; i <= 15; i++)
        {
            StoredSnapshot snap = store.SaveSnapshot(w1, [CreateSyntheticNode($"item-{i}", i, w1.Generation)], DateTimeOffset.UtcNow);
            Assert.Equal($"s{i}", snap.SnapshotId);
            Assert.Equal(i, snap.SnapshotSeq);
        }

        // 单窗口最多保留最近 12 个快照（s1..s3 应已淘汰，s4..s15 应保留）
        Assert.Equal(SnapshotStore.MaxSnapshotsPerWindow, store.GetWindowSnapshotCount(w1));
        Assert.False(store.TryGetNode(w1, new ElementRef(1, 1), out _, out ErrorCode evictedErr));
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, evictedErr);
        Assert.True(store.TryGetNode(w1, new ElementRef(4, 1), out SnapshotNodeRecord? kept, out ErrorCode okErr));
        Assert.Equal(ErrorCode.None, okErr);
        Assert.NotNull(kept);

        // 跨多窗口写入超过 48 个全局上限时触发全局淘汰
        for (int winIdx = 2; winIdx <= 6; winIdx++)
        {
            WindowIdentity win = CreateSyntheticIdentity(hwnd: 0x1000 + winIdx, generation: 1);
            for (int k = 1; k <= 10; k++)
            {
                store.SaveSnapshot(win, [CreateSyntheticNode($"w{winIdx}-{k}", k, win.Generation)], DateTimeOffset.UtcNow);
            }
        }

        Assert.Equal(SnapshotStore.MaxTotalSnapshots, store.TotalSnapshotCount);

        // InvalidateWindow 清理目标窗口全部快照
        WindowIdentity w6 = CreateSyntheticIdentity(hwnd: 0x1006, generation: 1);
        Assert.True(store.GetWindowSnapshotCount(w6) > 0);
        store.InvalidateWindow(w6);
        Assert.Equal(0, store.GetWindowSnapshotCount(w6));
    }

    [Fact]
    public void SnapshotStore_CrossWorkerEpochs_NeverCollideOnSnapshotSeq()
    {
        WindowIdentity target = CreateSyntheticIdentity(hwnd: 0x2001, generation: 1);

        var epoch1Store = new SnapshotStore(workerEpoch: 1);
        StoredSnapshot snapE1 = epoch1Store.SaveSnapshot(target, [CreateSyntheticNode("btn", 1, target.Generation)], DateTimeOffset.UtcNow);
        Assert.Equal(1, snapE1.SnapshotSeq);
        Assert.Equal("s1", snapE1.SnapshotId);

        var epoch2Store = new SnapshotStore(workerEpoch: 2);
        StoredSnapshot snapE2 = epoch2Store.SaveSnapshot(target, [CreateSyntheticNode("btn-new", 1, target.Generation)], DateTimeOffset.UtcNow);
        Assert.Equal(1 + SnapshotStore.EpochSequenceStride, snapE2.SnapshotSeq);
        Assert.NotEqual(snapE1.SnapshotSeq, snapE2.SnapshotSeq);

        Assert.False(epoch2Store.TryGetNode(target, new ElementRef(1, 1), out _, out ErrorCode staleErr));
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, staleErr);
        Assert.True(epoch2Store.TryGetNode(target, new ElementRef(snapE2.SnapshotSeq, 1), out _, out ErrorCode okErr));
        Assert.Equal(ErrorCode.None, okErr);
    }

    [Fact]
    public async Task UiaEngine_ObserveExecuteReadbackWaiterAndGuards_WorkOnRealOffscreenWpfFixture()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync();
        WindowIdentity target = fixture.Identity;
        var windowRef = new WindowRef("w_test_wpf");

        using var engine = new UiaEngine(workerEpoch: 1);

        // 1. ObserveTreeAsync 枚举核心控件并严格屏蔽密码控件值
        ElementSnapshotSummary snapshot = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        Assert.Equal("s1", snapshot.SnapshotId);
        Assert.False(snapshot.Truncated);

        ObservedElement btnSubmit = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");
        ObservedElement txtInput = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement pwdInput = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "密码框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement chkOption = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "启用选项" && e.Fingerprint.ControlType == "CheckBox");
        ObservedElement cmbOptions = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "下拉框" && e.Fingerprint.ControlType == "ComboBox");
        ObservedElement lstItems = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "列表框" && e.Fingerprint.ControlType == "List");
        ObservedElement scrollArea = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "滚动面板" && e.Fingerprint.ControlType == "Pane");
        ObservedElement lstItem2 = Assert.Single(snapshot.Elements, e => e.Fingerprint.Name == "项目2" && e.Fingerprint.ControlType == "ListItem");

        Assert.NotNull(lstItems);
        Assert.True(pwdInput.IsPassword);
        Assert.Null(pwdInput.SafeValuePreview);
        Assert.False(txtInput.IsPassword);

        // 2. SetText("hello-uia") + 回读确认
        OperationResult setTextRes = await engine.ExecuteAsync(
            "op-set-text",
            windowRef,
            target,
            workerEpoch: 1,
            txtInput.Ref,
            ActionKind.SetText,
            textValue: "hello-uia",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, setTextRes.Envelope.Status);
        Assert.Equal(ErrorCode.None, setTextRes.Envelope.Reason);
        Assert.True(setTextRes.Dispatched);
        Assert.True(setTextRes.Confirmed);

        // 3. Toggle CheckBox + 回读确认（含幂等重复置 true）
        OperationResult toggleRes = await engine.ExecuteAsync(
            "op-toggle-1",
            windowRef,
            target,
            workerEpoch: 1,
            chkOption.Ref,
            ActionKind.Toggle,
            textValue: null,
            desiredToggle: true,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, toggleRes.Envelope.Status);
        Assert.True(toggleRes.Confirmed);

        OperationResult toggleIdempotentRes = await engine.ExecuteAsync(
            "op-toggle-idempotent",
            windowRef,
            target,
            workerEpoch: 1,
            chkOption.Ref,
            ActionKind.Toggle,
            textValue: null,
            desiredToggle: true,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, toggleIdempotentRes.Envelope.Status);
        Assert.True(toggleIdempotentRes.Confirmed);

        // 4. Select / Expand / Collapse / Scroll 验证
        OperationResult selectRes = await engine.ExecuteAsync(
            "op-select",
            windowRef,
            target,
            1,
            lstItem2.Ref,
            ActionKind.Select,
            null,
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, selectRes.Envelope.Status);
        Assert.True(selectRes.Confirmed);

        OperationResult expandRes = await engine.ExecuteAsync(
            "op-expand",
            windowRef,
            target,
            1,
            cmbOptions.Ref,
            ActionKind.Expand,
            null,
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, expandRes.Envelope.Status);
        Assert.True(expandRes.Confirmed);

        OperationResult collapseRes = await engine.ExecuteAsync(
            "op-collapse",
            windowRef,
            target,
            1,
            cmbOptions.Ref,
            ActionKind.Collapse,
            null,
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, collapseRes.Envelope.Status);
        Assert.True(collapseRes.Confirmed);

        OperationResult scrollRes = await engine.ExecuteAsync(
            "op-scroll",
            windowRef,
            target,
            1,
            scrollArea.Ref,
            ActionKind.Scroll,
            null,
            null,
            scrollH: null,
            scrollV: 50.0,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, scrollRes.Envelope.Status);
        Assert.True(scrollRes.Confirmed);

        // 5. Invoke "提交" 按钮并 WaitForAsync(TextContains, ExpectedValue="count:1")
        OperationResult invokeRes = await engine.ExecuteAsync(
            "op-invoke",
            windowRef,
            target,
            workerEpoch: 1,
            btnSubmit.Ref,
            ActionKind.Invoke,
            textValue: null,
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, invokeRes.Envelope.Status);
        Assert.True(invokeRes.Confirmed);

        WaitForResult waitRes = await engine.WaitForAsync(
            target,
            WaitConditionKind.TextContains,
            queryOrProperty: null,
            expectedValue: "count:1",
            timeoutMs: 3000,
            CancellationToken.None);

        Assert.True(waitRes.Matched, waitRes.Detail);
        Assert.False(string.IsNullOrWhiteSpace(waitRes.SnapshotId));

        // 6. 对密码框尝试 SetText 无条件返回 ERR_SENSITIVE_TARGET
        OperationResult passwordWriteRes = await engine.ExecuteAsync(
            "op-password-write",
            windowRef,
            target,
            workerEpoch: 1,
            pwdInput.Ref,
            ActionKind.SetText,
            textValue: "ShouldBeBlocked",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Rejected, passwordWriteRes.Envelope.Status);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, passwordWriteRes.Envelope.Reason);
        Assert.False(passwordWriteRes.Confirmed);

        // 7. 错误 Generation 与伪造过期 ElementRef 均返回 ERR_STALE_TARGET
        OperationResult wrongGenRes = await engine.ExecuteAsync(
            "op-wrong-gen",
            windowRef,
            target with { Generation = target.Generation + 10 },
            workerEpoch: 1,
            btnSubmit.Ref,
            ActionKind.Invoke,
            null,
            null,
            null,
            null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Rejected, wrongGenRes.Envelope.Status);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, wrongGenRes.Envelope.Reason);

        OperationResult forgedRefRes = await engine.ExecuteAsync(
            "op-forged-ref",
            windowRef,
            target,
            workerEpoch: 1,
            new ElementRef(999, 1),
            ActionKind.Invoke,
            null,
            null,
            null,
            null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Rejected, forgedRefRes.Envelope.Status);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, forgedRefRes.Envelope.Reason);

        // 8. 增量观察与 sinceSnapshotId 差异摘要
        TreeReadOutcome diffOutcome = await engine.ObserveTreeDetailedAsync(
            target,
            query: "TxtInput",
            scopeElement: null,
            sinceSnapshotId: snapshot.SnapshotId,
            maxNodes: 20,
            maxDepth: 12,
            windowRef,
            CancellationToken.None);

        Assert.NotNull(diffOutcome.DiffSummaryJson);
        ObservedElement updatedTxtInput = Assert.Single(diffOutcome.Summary.Elements);
        Assert.Equal("hello-uia", updatedTxtInput.SafeValuePreview);
    }

    [Fact]
    public void SnapshotStore_HighEpochNoOverflow_And_MonotonicBaseAcrossEpochs()
    {
        WindowIdentity target = CreateSyntheticIdentity(hwnd: 0x9001, generation: 1);
        (ObservedElement Observed, SnapshotNodeRecord Record) node = CreateSyntheticNode("提交", 1, generation: 1);

        var store1 = new SnapshotStore(workerEpoch: 1);
        StoredSnapshot s1 = store1.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        StoredSnapshot s2 = store1.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        Assert.Equal(1, s1.SnapshotSeq);
        Assert.Equal(2, s2.SnapshotSeq);

        var store2 = new SnapshotStore(workerEpoch: 2, initialSequenceBase: 105_000);
        StoredSnapshot s3 = store2.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        Assert.Equal(105_001, s3.SnapshotSeq);
        Assert.False(store2.TryGetNode(target, new ElementRef(1, 1), out _, out ErrorCode staleErr));
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, staleErr);

        // 高 Epoch（例如 30,000）不得抛出 OverflowException 且序列号必须保持正数递增
        var highEpochStore = new SnapshotStore(workerEpoch: 30_000);
        StoredSnapshot h1 = highEpochStore.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        StoredSnapshot h2 = highEpochStore.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        Assert.True(h1.SnapshotSeq > 0);
        Assert.Equal(h1.SnapshotSeq + 1, h2.SnapshotSeq);
    }

    [Fact]
    public void SnapshotStore_SequenceExhaustion_FailsClosed_WithoutOverflowOrReuse()
    {
        WindowIdentity target = CreateSyntheticIdentity(hwnd: 0x9101, generation: 1);
        (ObservedElement Observed, SnapshotNodeRecord Record) node = CreateSyntheticNode("提交", 1, generation: 1);

        Assert.Throws<ArgumentOutOfRangeException>(() => new SnapshotStore(workerEpoch: 1, initialSequenceBase: int.MaxValue));

        var storeNearCeiling = new SnapshotStore(workerEpoch: 1, initialSequenceBase: int.MaxValue - 1);
        StoredSnapshot lastValid = storeNearCeiling.SaveSnapshot(target, [node], DateTimeOffset.UtcNow);
        Assert.Equal(int.MaxValue, lastValid.SnapshotSeq);
        Assert.Equal($"s{int.MaxValue}", lastValid.SnapshotId);

        UiaOperationException ex = Assert.Throws<UiaOperationException>(() =>
            storeNearCeiling.SaveSnapshot(target, [node], DateTimeOffset.UtcNow));
        Assert.Equal(ErrorCode.ERR_INTERNAL, ex.ErrorCode);
        Assert.False(ex.Dispatched);
    }

    [Fact]
    public async Task UiaEngine_EventDrivenSubtreeCache_RefreshesSetText_InvalidatesOnInvoke_AndRespectsBoundedObserve()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync();
        WindowIdentity target = fixture.Identity;
        var windowRef = new WindowRef("w_test_cache");

        using var engine = new UiaEngine(workerEpoch: 1);

        // 冷启动第一次遍历仅挂载事件监听（不发布未覆盖快照），第二次遍历才凭遍历前版本号写入可复用基准
        ElementSnapshotSummary s1 = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        Assert.Equal(1, engine.FullWalkCount);
        Assert.Equal(0, engine.EventCacheFastPathHitCount);

        ElementSnapshotSummary s2 = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        Assert.Equal(2, engine.FullWalkCount);
        Assert.Equal(0, engine.EventCacheFastPathHitCount);

        // 纯 observe 进入稳态后必须命中事件缓存快路径（容忍 2 核 VM 上 WPF 启动期迟到布局事件触发一次安全重读）
        ElementSnapshotSummary s2Hit = await ObserveUntilEventCacheFastPathHitAsync(engine, target);

        Assert.True(s2Hit.SnapshotSeq >= 3);
        Assert.True(engine.EventCacheFastPathHitCount >= 1);

        ObservedElement txtInput = Assert.Single(s2Hit.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement pwdInput = Assert.Single(s2Hit.Elements, e => e.Fingerprint.Name == "密码框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement btnSubmit = Assert.Single(s2Hit.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");
        Assert.Single(s2Hit.Elements, e => e.Fingerprint.Name == "count:0" && e.Fingerprint.ControlType == "Text");
        Assert.True(pwdInput.IsPassword);
        Assert.Null(pwdInput.SafeValuePreview);

        // SetText 后立即 observe（未触发空闲预刷）必须同步失效全量重采，严禁返回混合旧快照
        long walksBeforeAlpha = engine.FullWalkCount;
        OperationResult setTextAlphaRes = await engine.ExecuteAsync(
            "op-cache-settext-alpha",
            windowRef,
            target,
            workerEpoch: 1,
            txtInput.Ref,
            ActionKind.SetText,
            textValue: "cache-alpha",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, setTextAlphaRes.Envelope.Status);
        Assert.True(setTextAlphaRes.Dispatched);
        Assert.True(setTextAlphaRes.Confirmed);

        ElementSnapshotSummary s3 = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        Assert.Equal(s2Hit.SnapshotSeq + 1, s3.SnapshotSeq);
        Assert.Equal(walksBeforeAlpha + 1, engine.FullWalkCount);
        ObservedElement txtInput3 = Assert.Single(s3.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement pwdInput3 = Assert.Single(s3.Elements, e => e.Fingerprint.Name == "密码框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("cache-alpha", txtInput3.SafeValuePreview);
        Assert.True(pwdInput3.IsPassword);
        Assert.Null(pwdInput3.SafeValuePreview);

        // SetText 后经空闲 16 属性全树预刷（不分配 SnapshotSeq），下一次 observe 序号紧接递增且稳态命中缓存快路径
        OperationResult setTextBetaRes = await engine.ExecuteAsync(
            "op-cache-settext-beta",
            windowRef,
            target,
            workerEpoch: 1,
            txtInput3.Ref,
            ActionKind.SetText,
            textValue: "cache-beta",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, setTextBetaRes.Envelope.Status);
        Assert.True(setTextBetaRes.Dispatched);
        Assert.True(setTextBetaRes.Confirmed);

        long walksBeforeBetaRefresh = engine.FullWalkCount;
        await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
        Assert.True(engine.FullWalkCount >= walksBeforeBetaRefresh + 1);

        ElementSnapshotSummary s4First = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);
        Assert.Equal(s3.SnapshotSeq + 1, s4First.SnapshotSeq);

        ElementSnapshotSummary s4 = await ObserveUntilEventCacheFastPathHitAsync(engine, target);
        Assert.True(engine.EventCacheFastPathHitCount >= 2);
        ObservedElement txtInput4 = Assert.Single(s4.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement pwdInput4 = Assert.Single(s4.Elements, e => e.Fingerprint.Name == "密码框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("cache-beta", txtInput4.SafeValuePreview);
        Assert.True(pwdInput4.IsPassword);
        Assert.Null(pwdInput4.SafeValuePreview);

        long walksBeforeInvoke = engine.FullWalkCount;
        OperationResult invokeRes = await engine.ExecuteAsync(
            "op-cache-invoke",
            windowRef,
            target,
            workerEpoch: 1,
            btnSubmit.Ref,
            ActionKind.Invoke,
            textValue: null,
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, invokeRes.Envelope.Status);
        Assert.True(invokeRes.Confirmed);

        ElementSnapshotSummary s5 = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        Assert.Equal(walksBeforeInvoke + 1, engine.FullWalkCount);
        Assert.Single(s5.Elements, e => e.Fingerprint.Name == "count:1" && e.Fingerprint.ControlType == "Text");
        ObservedElement txtInput5 = Assert.Single(s5.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("cache-beta", txtInput5.SafeValuePreview);

        ElementSnapshotSummary bounded = await engine.ObserveTreeAsync(
            target,
            query: null,
            scopeElement: null,
            maxNodes: 5,
            maxDepth: 12,
            CancellationToken.None);

        Assert.True(bounded.Truncated);
        Assert.InRange(bounded.Elements.Count, 1, 5);
        Assert.Equal(walksBeforeInvoke + 2, engine.FullWalkCount);
    }

    [Fact]
    public async Task UiaEngine_EventDrivenSubtreeCache_DetectsSynchronousLabelUpdateOnSetText()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-SyncLabelOnInput");
        WindowIdentity target = fixture.Identity;
        var windowRef = new WindowRef("w_test_sync_label");

        using var engine = new UiaEngine(workerEpoch: 1);

        // 两步冷启动预热后进入稳态并命中事件缓存快路径
        _ = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        _ = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ElementSnapshotSummary hit1 = await ObserveUntilEventCacheFastPathHitAsync(engine, target);
        Assert.True(engine.EventCacheFastPathHitCount >= 1);
        Assert.Single(hit1.Elements, e => e.Fingerprint.Name == "action:ready" && e.Fingerprint.ControlType == "Text");
        ObservedElement txtInput1 = Assert.Single(hit1.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        // 第一次 SetText 后立即 observe（无预刷）：同步全量重采，绝不返回“新输入框值+旧标签”
        long walksBeforeAlpha = engine.FullWalkCount;
        OperationResult setAlpha = await engine.ExecuteAsync(
            "op-sync-alpha",
            windowRef,
            target,
            workerEpoch: 1,
            txtInput1.Ref,
            ActionKind.SetText,
            textValue: "linked-alpha",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setAlpha.Envelope.Status);

        ElementSnapshotSummary sAlpha = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        Assert.Equal(walksBeforeAlpha + 1, engine.FullWalkCount);
        ObservedElement txtInput2 = Assert.Single(sAlpha.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("linked-alpha", txtInput2.SafeValuePreview);
        Assert.Single(sAlpha.Elements, e => e.Fingerprint.Name == "input:linked-alpha" && e.Fingerprint.ControlType == "Text");

        // 第二次 SetText 同步联动改动标签后经空闲 16 属性预刷：后续 observe 命中缓存且同时包含最新文本框值与最新联动标签
        OperationResult setBeta = await engine.ExecuteAsync(
            "op-sync-beta",
            windowRef,
            target,
            workerEpoch: 1,
            txtInput2.Ref,
            ActionKind.SetText,
            textValue: "linked-beta",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setBeta.Envelope.Status);

        await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
        ElementSnapshotSummary sBeta = await ObserveUntilEventCacheFastPathHitAsync(engine, target);
        ObservedElement txtInput3 = Assert.Single(sBeta.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("linked-beta", txtInput3.SafeValuePreview);
        Assert.Single(sBeta.Elements, e => e.Fingerprint.Name == "input:linked-beta" && e.Fingerprint.ControlType == "Text");
    }

    [Fact]
    public async Task UiaEngine_EventDrivenSubtreeCache_SyncLabelOnInput_ConsecutiveRounds_NeverReturnsMixedSnapshot()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-SyncLabelOnInput-Loop");
        WindowIdentity target = fixture.Identity;
        var windowRef = new WindowRef("w_test_sync_loop");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ElementSnapshotSummary baseline = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ObservedElement input = Assert.Single(baseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        for (int round = 0; round < 5; round++)
        {
            string value = $"sync-round-{round}";
            OperationResult setRes = await engine.ExecuteAsync(
                $"op-sync-loop-{round}",
                windowRef,
                target,
                workerEpoch: 1,
                input.Ref,
                ActionKind.SetText,
                textValue: value,
                desiredToggle: null,
                scrollH: null,
                scrollV: null,
                CancellationToken.None);
            Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);
            Assert.True(setRes.Dispatched);
            Assert.True(setRes.Confirmed);

            await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
            long hitsBefore = engine.EventCacheFastPathHitCount;
            long walksBefore = engine.FullWalkCount;

            ElementSnapshotSummary obs = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
            long fastDelta = engine.EventCacheFastPathHitCount - hitsBefore;
            long walkDelta = engine.FullWalkCount - walksBefore;
            // 慢机上 WPF 跨进程 UIA 事件可能晚于预刷到达而安全退回全量遍历；无论命中快路径还是退回重读，绝不允许混合快照。
            Assert.Equal(1, fastDelta + walkDelta);

            input = Assert.Single(obs.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
            Assert.Equal(value, input.SafeValuePreview);
            Assert.Single(obs.Elements, e => e.Fingerprint.Name == $"input:{value}" && e.Fingerprint.ControlType == "Text");
        }

        // 无外部写变更的稳态连读必须确定性命中事件缓存快路径
        ElementSnapshotSummary quietObs = await ObserveUntilEventCacheFastPathHitAsync(engine, target);
        Assert.Single(quietObs.Elements, e => e.Fingerprint.Name == "input:sync-round-4" && e.Fingerprint.ControlType == "Text");

        // 未经后台预刷直接 observe 也必须同步全量重采且同时包含新文本框值与新兄弟标签
        long walksBeforeImmediate = engine.FullWalkCount;
        OperationResult immediateSet = await engine.ExecuteAsync(
            "op-sync-loop-immediate",
            windowRef,
            target,
            workerEpoch: 1,
            input.Ref,
            ActionKind.SetText,
            textValue: "sync-immediate-final",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, immediateSet.Envelope.Status);

        ElementSnapshotSummary immediateObs = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        Assert.Equal(walksBeforeImmediate + 1, engine.FullWalkCount);
        ObservedElement finalInput = Assert.Single(immediateObs.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal("sync-immediate-final", finalInput.SafeValuePreview);
        Assert.Single(immediateObs.Elements, e => e.Fingerprint.Name == "input:sync-immediate-final" && e.Fingerprint.ControlType == "Text");
    }

    [Fact]
    public async Task UiaEngine_SlowBackgroundRefreshOnWindowA_DoesNotBlockForegroundObserveOrWaitForOnWindowB()
    {
        using FixtureWpfSession fixtureA = await FixtureWpfSession.StartAsync(title: "UiaTests-HangAfterTrigger-A");
        using FixtureWpfSession fixtureB = await FixtureWpfSession.StartAsync(title: "UiaTests-Healthy-B");
        WindowIdentity targetA = fixtureA.Identity;
        WindowIdentity targetB = fixtureB.Identity;
        var winRefA = new WindowRef("w_slow_a");
        var winRefB = new WindowRef("w_healthy_b");

        using var engine = new UiaEngine(workerEpoch: 1);

        // 1. 预热窗口 A 的事件缓存基线
        _ = await engine.ObserveTreeAsync(targetA, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ElementSnapshotSummary baselineA = await engine.ObserveTreeAsync(targetA, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ObservedElement inputA = Assert.Single(baselineA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        // 2. 在 A 上执行一次写操作令缓存失效，随后用确定性门闩阻塞后台预刷（不叠加额外夹具卡死）
        OperationResult setDirty = await engine.ExecuteAsync(
            "op-barrier-slow-a",
            winRefA,
            targetA,
            workerEpoch: 1,
            inputA.Ref,
            ActionKind.SetText,
            textValue: "barrier-slow-a",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setDirty.Envelope.Status);
        Assert.True(setDirty.Confirmed);

        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgRelease = new ManualResetEventSlim(false);
        int bgHooked = 0;
        long aCompletedTicks = 0;
        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHooked, 1) == 0)
            {
                bgEntered.TrySetResult();
                // 显式门闩 + 15s 外层看门狗，由测试在 B 完成后主动释放，避免慢机上过早自行放行
                bgRelease.Wait(TimeSpan.FromSeconds(15));
            }
        };

        async Task RunBgRefreshAAsync()
        {
            try
            {
                await engine.RefreshSubscribedCacheAsync(targetA, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref aCompletedTicks, Stopwatch.GetTimestamp());
            }
        }

        try
        {
            // 启动 A 的后台预刷，确定性阻塞在主 UIA 线程 Traverse 循环中
            Task bgRefreshA = RunBgRefreshAAsync();
            await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 3. 当 A 正在主 UIA 线程后台预刷卡顿期间，对健康窗口 B 发起前台 observe、wait_for 与 execute，必须命中逃生线程并在 A 释放前完成
            ElementSnapshotSummary obsB = await engine.ObserveTreeAsync(
                targetB,
                query: null,
                scopeElement: null,
                maxNodes: 150,
                maxDepth: 12,
                CancellationToken.None);
            ObservedElement btnB = Assert.Single(obsB.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");

            WaitForResult waitB = await engine.WaitForAsync(
                targetB,
                WaitConditionKind.TextContains,
                queryOrProperty: null,
                expectedValue: "count:0",
                timeoutMs: 3000,
                CancellationToken.None);
            Assert.True(waitB.Matched, waitB.Detail);

            OperationResult invokeB = await engine.ExecuteAsync(
                "op-invoke-b",
                winRefB,
                targetB,
                workerEpoch: 1,
                btnB.Ref,
                ActionKind.Invoke,
                textValue: null,
                desiredToggle: null,
                scrollH: null,
                scrollV: null,
                CancellationToken.None);
            long bCompletedTicks = Stopwatch.GetTimestamp();

            Assert.Equal(OperationStatus.Ok, invokeB.Envelope.Status);
            Assert.True(invokeB.Confirmed);
            Assert.True(engine.EscapeRouteCount >= 3, $"窗口 B 的 Observe/WaitFor/Execute 应经逃生线程执行，实际 EscapeRouteCount={engine.EscapeRouteCount}");
            Assert.False(bgRefreshA.IsCompleted);
            Assert.Equal(0L, Volatile.Read(ref aCompletedTicks));

            bgRelease.Set();
            await bgRefreshA.WaitAsync(TimeSpan.FromSeconds(10));
            long finalACompletedTicks = Volatile.Read(ref aCompletedTicks);
            Assert.True(finalACompletedTicks > 0 && bCompletedTicks < finalACompletedTicks,
                $"窗口 B 应在窗口 A 预刷完成前独立结束（bTicks={bCompletedTicks}, aTicks={finalACompletedTicks}）");
            Assert.False(engine.IsWindowIncrementalOnlyForTest(targetA));
            Assert.Equal(0, engine.ActivePrimaryOpsForTest);
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);
        }
        finally
        {
            bgRelease.Set();
            engine.BeforeTreeNodeDequeueForTest = null;
        }
    }

    [Fact]
    public async Task UiaEngine_ConcurrentEscapeAndSameWindowRouting_DoesNotSplitWindowAndRecoversCleanly()
    {
        using FixtureWpfSession fixtureA = await FixtureWpfSession.StartAsync(title: "UiaTests-SlowBg-P11A");
        using FixtureWpfSession fixtureB = await FixtureWpfSession.StartAsync(title: "UiaTests-Healthy-P11B");
        WindowIdentity targetA = fixtureA.Identity;
        WindowIdentity targetB = fixtureB.Identity;
        var winRefA = new WindowRef("w_p11_a");
        var winRefB = new WindowRef("w_p11_b");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(targetA, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ElementSnapshotSummary baseA = await engine.ObserveTreeAsync(targetA, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ObservedElement inputA = Assert.Single(baseA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        ElementSnapshotSummary baseB = await engine.ObserveTreeAsync(targetB, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ObservedElement btnB = Assert.Single(baseB.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");

        OperationResult setHang = await engine.ExecuteAsync(
            "op-p11-hang-a",
            winRefA,
            targetA,
            1,
            inputA.Ref,
            ActionKind.SetText,
            "slow-a",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setHang.Envelope.Status);

        var escapeWalkThreads = new System.Collections.Concurrent.ConcurrentBag<string>();
        bool recordEscapeWalkThreads = true;
        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgRelease = new ManualResetEventSlim(false);
        int bgHooked = 0;

        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHooked, 1) == 0)
            {
                bgEntered.TrySetResult();
                bgRelease.Wait(TimeSpan.FromSeconds(15));
                return;
            }

            if (win.Hwnd == targetB.Hwnd && Volatile.Read(ref recordEscapeWalkThreads))
            {
                escapeWalkThreads.Add(Thread.CurrentThread.Name ?? "<unnamed>");
            }
        };

        try
        {
            Task bgRefreshA = engine.RefreshSubscribedCacheAsync(targetA, CancellationToken.None);
            await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 并发同窗 B 发起 Observe + WaitFor + Execute，原子路由必须全部保持在同一逃生线程，禁止同窗并发分裂
            // 等待条件取 BtnSubmit 点击不会修改的不变文本 "action:ready"，避免并发执行顺序导致 "count:0" 已被改写为 "count:1"
            Task<ElementSnapshotSummary> obsTask = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
            Task<WaitForResult> waitTask = engine.WaitForAsync(targetB, WaitConditionKind.TextContains, null, "action:ready", 3000, CancellationToken.None);
            Task<OperationResult> actTask = engine.ExecuteAsync("op-p11-invoke-b", winRefB, targetB, 1, btnB.Ref, ActionKind.Invoke, null, null, null, null, CancellationToken.None);

            await Task.WhenAll(obsTask, waitTask, actTask);
            ElementSnapshotSummary obsResult = await obsTask;
            WaitForResult waitResult = await waitTask;
            OperationResult actResult = await actTask;
            Assert.NotEmpty(obsResult.Elements);
            Assert.True(waitResult.Matched, waitResult.Detail);
            Assert.Equal(OperationStatus.Ok, actResult.Envelope.Status);
            Assert.True(actResult.Confirmed);

            Volatile.Write(ref recordEscapeWalkThreads, false);
            Assert.NotEmpty(escapeWalkThreads);
            Assert.All(escapeWalkThreads, threadName => Assert.Equal("PhantomWin.Uia.Escape", threadName));
            Assert.True(engine.EscapeRouteCount >= 3);

            bgRelease.Set();
            await bgRefreshA;
            Assert.Equal(0, engine.ActivePrimaryOpsForTest);
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);
        }
        finally
        {
            bgRelease.Set();
        }

        // 预取消令牌入队前与已入队待执行取消路径清理均不得泄漏路由计数（主线程 + 逃生线程同窗）
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.ObserveTreeAsync(targetB, null, null, 150, 12, canceledCts.Token));
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
        Assert.Equal(0, engine.ActiveEscapeOpsForTest);

        var primaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var primaryHold = new ManualResetEventSlim(false);
        int primaryHooked = 0;
        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref primaryHooked, 1) == 0)
            {
                primaryEntered.TrySetResult();
                primaryHold.Wait(TimeSpan.FromSeconds(15));
            }
        };

        // 显式令 targetA 缓存失效，确保 primaryFirst 必定进入全树遍历并命中 primaryEntered 门闩（不依赖上一步后台预刷是否超预算）
        engine.InvalidateWindow(targetA);
        Task<ElementSnapshotSummary> primaryFirst = engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        try
        {
            await primaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var queuedPrimaryCts = new CancellationTokenSource();
            Task queuedPrimarySecond = engine.ObserveTreeAsync(targetA, null, null, 150, 12, queuedPrimaryCts.Token);
            Assert.True(engine.ActivePrimaryOpsForTest >= 2);
            queuedPrimaryCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedPrimarySecond);
            Assert.True(
                SpinWait.SpinUntil(() => engine.ActivePrimaryOpsForTest == 1, TimeSpan.FromSeconds(2)),
                $"主线程已入队取消后计数应立即回落为 1，实际={engine.ActivePrimaryOpsForTest}");
        }
        finally
        {
            primaryHold.Set();
            engine.BeforeTreeNodeDequeueForTest = null;
        }

        ElementSnapshotSummary refreshedA = await primaryFirst;
        inputA = Assert.Single(refreshedA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);

        // 逃生线程同窗已入队待执行任务取消：先占住主线程（targetA 慢预刷），再占住逃生线程（targetB）并取消排队中的第二个 targetB 请求
        OperationResult setHoldA = await engine.ExecuteAsync(
            "op-p11-hold-a2",
            winRefA,
            targetA,
            1,
            inputA.Ref,
            ActionKind.SetText,
            "hold-a2",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setHoldA.Envelope.Status);

        var bgHoldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var escapeHoldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgHold2 = new ManualResetEventSlim(false);
        using var escapeHold2 = new ManualResetEventSlim(false);
        int bgHook2 = 0;
        int escHook2 = 0;
        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHook2, 1) == 0)
            {
                bgHoldEntered.TrySetResult();
                bgHold2.Wait(TimeSpan.FromSeconds(15));
                return;
            }

            if (win.Hwnd == targetB.Hwnd && Interlocked.Exchange(ref escHook2, 1) == 0)
            {
                escapeHoldEntered.TrySetResult();
                escapeHold2.Wait(TimeSpan.FromSeconds(15));
            }
        };

        Task bgHoldRefresh = engine.RefreshSubscribedCacheAsync(targetA, CancellationToken.None);
        Task escapeFirst = Task.CompletedTask;
        try
        {
            await bgHoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            escapeFirst = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
            await escapeHoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var queuedEscapeCts = new CancellationTokenSource();
            Task queuedEscapeSecond = engine.ObserveTreeAsync(targetB, null, null, 150, 12, queuedEscapeCts.Token);
            Assert.True(engine.ActiveEscapeOpsForTest >= 2);
            queuedEscapeCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedEscapeSecond);
            Assert.True(
                SpinWait.SpinUntil(() => engine.ActiveEscapeOpsForTest == 1, TimeSpan.FromSeconds(2)),
                $"逃生线程已入队取消后计数应立即回落为 1，实际={engine.ActiveEscapeOpsForTest}");
        }
        finally
        {
            escapeHold2.Set();
            bgHold2.Set();
            engine.BeforeTreeNodeDequeueForTest = null;
        }

        await escapeFirst;
        await bgHoldRefresh;
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
        Assert.Equal(0, engine.ActiveEscapeOpsForTest);

        // 恢复后健康窗口 B 回到主 UIA 线程执行并可重新命中事件缓存快路径
        var primaryWalkThreads = new System.Collections.Concurrent.ConcurrentBag<string>();
        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetB.Hwnd)
            {
                primaryWalkThreads.Add(Thread.CurrentThread.Name ?? "<unnamed>");
            }
        };
        _ = await engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
        _ = await engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
        long fastBefore = engine.EventCacheFastPathHitCount;
        _ = await ObserveUntilEventCacheFastPathHitAsync(engine, targetB);
        engine.BeforeTreeNodeDequeueForTest = null;

        Assert.NotEmpty(primaryWalkThreads);
        Assert.All(primaryWalkThreads, threadName => Assert.Equal("PhantomWin.Uia.Mta", threadName));
        Assert.True(engine.EventCacheFastPathHitCount >= fastBefore + 1);
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
        Assert.Equal(0, engine.ActiveEscapeOpsForTest);
    }

    [Fact]
    public async Task UiaEngine_RefreshSubscribedCache_OuterCancelDoesNotDisableInternalBudgetTimer()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-BgBudget-P12");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_bg_budget");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseline = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ObservedElement input = Assert.Single(baseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedBefore, out _));
        Assert.True(engine.TryGetEventCacheStateForTest(target, out _, out _, out long capturedBefore, out _));

        OperationResult setRes = await engine.ExecuteAsync(
            "op-budget-set",
            winRef,
            target,
            1,
            input.Ref,
            ActionKind.SetText,
            "budget-check",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);

        var walkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var walkFinished = new TaskCompletionSource<(bool CanceledByBudget, long ElapsedMs)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int hookedOnce = 0;

        engine.BeforeTreeNodeDequeueForTest = (win, walkCt) =>
        {
            if (win.Hwnd != target.Hwnd || Interlocked.Exchange(ref hookedOnce, 1) != 0)
            {
                return;
            }

            var walkSw = Stopwatch.StartNew();
            walkEntered.TrySetResult();
            bool signaled = walkCt.WaitHandle.WaitOne(1800);
            walkSw.Stop();
            walkFinished.TrySetResult((signaled && walkCt.IsCancellationRequested, walkSw.ElapsedMilliseconds));
        };

        using var callerCts = new CancellationTokenSource();
        Task bgTask = engine.RefreshSubscribedCacheAsync(target, callerCts.Token);

        await walkEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 触发外部取消（模拟 Worker onBeforeRequest 取消 pendingRefreshCts）
        callerCts.Cancel();

        await bgTask.WaitAsync(TimeSpan.FromSeconds(5));
        (bool canceledByBudget, long walkMs) = await walkFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        engine.BeforeTreeNodeDequeueForTest = null;

        Assert.True(canceledByBudget, $"外层 ct 取消后内部 500ms budgetCts 仍必须准时触发取消，实际 elapsed={walkMs}ms");
        Assert.InRange(walkMs, 250, 1300);

        Assert.True(engine.TryGetEventCacheStateForTest(target, out bool hasEntry, out bool hasBaseline, out long capturedAfter, out long liveAfter));
        Assert.True(hasEntry);
        Assert.True(hasBaseline);
        Assert.Equal(capturedBefore, capturedAfter);
        Assert.True(liveAfter > capturedAfter, "被预算中断的后台预刷绝不能推进结构版本号掩盖脏缓存。");
        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedAfter, out _));
        Assert.Equal(cachedBefore, cachedAfter);
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
    }

    [Fact]
    public async Task TreeReader_BudgetCancelBeforeEventCacheCommit_SkipsStoreAndPreservesDirtyVersion()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-BgCommitCancel-P21");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_bg_commit_cancel");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseline = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ObservedElement input = Assert.Single(baseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedBefore, out _));
        Assert.True(engine.TryGetEventCacheStateForTest(target, out _, out _, out long capturedBefore, out _));

        OperationResult setRes = await engine.ExecuteAsync(
            "op-commit-cancel-set",
            winRef,
            target,
            1,
            input.Ref,
            ActionKind.SetText,
            "commit-boundary",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);

        var commitHookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool canceledAtCommit = false;
        int hookedOnce = 0;
        engine.BeforeEventCacheCommitForTest = (win, walkCt) =>
        {
            if (win.Hwnd != target.Hwnd || Interlocked.Exchange(ref hookedOnce, 1) != 0)
            {
                return;
            }

            commitHookEntered.TrySetResult();
            bool signaled = walkCt.WaitHandle.WaitOne(1800);
            canceledAtCommit = signaled && walkCt.IsCancellationRequested;
        };

        await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
        await commitHookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        engine.BeforeEventCacheCommitForTest = null;

        Assert.True(canceledAtCommit, "节点遍历完成、提交事件缓存前触发 500ms 预算取消必须命中二次 ct 检查");
        Assert.True(engine.TryGetEventCacheStateForTest(target, out bool hasEntry, out bool hasBaseline, out long capturedAfter, out long liveAfter));
        Assert.True(hasEntry);
        Assert.True(hasBaseline);
        Assert.Equal(capturedBefore, capturedAfter);
        Assert.True(liveAfter > capturedAfter);
        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedAfter, out _));
        Assert.Equal(cachedBefore, cachedAfter);
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
    }

    [Fact]
    public async Task FingerprintVerifier_DuplicateRuntimeId_RetainsAmbiguityWhenEnrichmentFails_RealUiaPath()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-VerifierAmbiguousEnrich");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_verifier_ambiguous");

        var store = new SnapshotStore();
        var verifier = new FingerprintVerifier(store);
        var treeReader = new TreeReader(store, verifier);
        using var uiaThread = new UiaThread();

        try
        {
            ElementSnapshotSummary summary = await uiaThread.InvokeAsync((uia, res) =>
                treeReader.ReadTree(uia, target, winRef, 1, null, null, null, 150, 12, true, res, ct: CancellationToken.None).Summary);
            ObservedElement submitBtn = Assert.Single(summary.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");

            // (a1) arrLen > 1 且第二个候选 fullCache 富化抛出异常：不得回退 null/WalkAndMatchCandidates 或降级为单候选成功
            verifier.DuplicateRuntimeIdMatchForTest = true;
            verifier.BeforeCandidateEnrichForTest = idx =>
            {
                if (idx == 1)
                {
                    throw new COMException("simulated partial candidate enrich failure", unchecked((int)0x80040201));
                }
            };

            (bool partialSuccess, ErrorCode partialErr, string[] partialHashes) = await uiaThread.InvokeAsync((uia, res) =>
            {
                VerifiedTargetResult vr = verifier.VerifyAndBind(uia, target, submitBtn.Ref, requireEnabled: true, sharedResources: res);
                UiaInteropHelpers.ReleaseComReference(vr.Element);
                UiaInteropHelpers.ReleaseComReference(vr.RootElement);
                string[] hashes = vr.Candidates?.Select(c => c.Fingerprint.AncestorPathHash).ToArray() ?? [];
                return (vr.IsSuccess, vr.Error, hashes);
            });

            Assert.False(partialSuccess);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, partialErr);
            Assert.Equal(2, partialHashes.Length);
            Assert.False(string.IsNullOrWhiteSpace(partialHashes[0]));
            Assert.Equal(string.Empty, partialHashes[1]);

            // (a2) arrLen > 1 且全部候选富化均抛出异常：仍必须保留 ERR_AMBIGUOUS_TARGET（绝不退化为 ERR_STALE_TARGET）
            verifier.BeforeCandidateEnrichForTest = _ =>
                throw new COMException("simulated total candidate enrich failure", unchecked((int)0x80040201));

            (bool allFailSuccess, ErrorCode allFailErr, int allFailCandidates) = await uiaThread.InvokeAsync((uia, res) =>
            {
                VerifiedTargetResult vr = verifier.VerifyAndBind(uia, target, submitBtn.Ref, requireEnabled: true, sharedResources: res);
                UiaInteropHelpers.ReleaseComReference(vr.Element);
                UiaInteropHelpers.ReleaseComReference(vr.RootElement);
                return (vr.IsSuccess, vr.Error, vr.Candidates?.Count ?? 0);
            });

            Assert.False(allFailSuccess);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, allFailErr);
            Assert.Equal(2, allFailCandidates);

            // (a3) arrLen > 1 且 1 项正常 + 1 项非抛异常静默读空 RuntimeId：阶段 1 与阶段 2 均必须保留 ERR_AMBIGUOUS_TARGET
            verifier.BeforeCandidateEnrichForTest = null;
            verifier.SimulateEmptyRuntimeIdForTest = idx => idx == 1;

            (bool oneEmptySuccess, ErrorCode oneEmptyErr, int oneEmptyCandidates) = await uiaThread.InvokeAsync((uia, res) =>
            {
                VerifiedTargetResult vr = verifier.VerifyAndBind(uia, target, submitBtn.Ref, requireEnabled: true, sharedResources: res);
                UiaInteropHelpers.ReleaseComReference(vr.Element);
                UiaInteropHelpers.ReleaseComReference(vr.RootElement);
                return (vr.IsSuccess, vr.Error, vr.Candidates?.Count ?? 0);
            });

            Assert.False(oneEmptySuccess);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, oneEmptyErr);
            Assert.Equal(1, oneEmptyCandidates);

            var confirmer = new ReadbackConfirmer();
            var execution = new PatternExecutionOutcome(true, true, ErrorCode.None, "invoked");
            ReadbackOutcome stage2OneEmpty = await confirmer.ConfirmAsync(
                uiaThread,
                (uia, res) =>
                {
                    VerifiedTargetResult rebind = verifier.VerifyAndBind(
                        uia,
                        target,
                        submitBtn.Ref,
                        requireEnabled: false,
                        sharedResources: res,
                        allowEmptySnapshotNameGrowth: true);
                    UiaInteropHelpers.ReleaseComReference(rebind.RootElement);
                    return (rebind.Element, rebind.IsSuccess ? ErrorCode.None : rebind.Error);
                },
                uia => UiaInteropHelpers.TryGetAliveRootElement(uia, target),
                ActionKind.Invoke,
                execution,
                textValue: null,
                desiredToggle: null,
                expectCondition: null,
                CancellationToken.None);
            Assert.False(stage2OneEmpty.Confirmed);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, stage2OneEmpty.Error);

            // (a4) arrLen > 1 且 2 项均非抛异常静默读空 RuntimeId：绝不退化为 ERR_STALE_TARGET 或 Invoke 成功
            verifier.SimulateEmptyRuntimeIdForTest = _ => true;

            (bool bothEmptySuccess, ErrorCode bothEmptyErr, int bothEmptyCandidates) = await uiaThread.InvokeAsync((uia, res) =>
            {
                VerifiedTargetResult vr = verifier.VerifyAndBind(uia, target, submitBtn.Ref, requireEnabled: true, sharedResources: res);
                UiaInteropHelpers.ReleaseComReference(vr.Element);
                UiaInteropHelpers.ReleaseComReference(vr.RootElement);
                return (vr.IsSuccess, vr.Error, vr.Candidates?.Count ?? 0);
            });

            Assert.False(bothEmptySuccess);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, bothEmptyErr);
            Assert.Equal(0, bothEmptyCandidates);

            ReadbackOutcome stage2BothEmpty = await confirmer.ConfirmAsync(
                uiaThread,
                (uia, res) =>
                {
                    VerifiedTargetResult rebind = verifier.VerifyAndBind(
                        uia,
                        target,
                        submitBtn.Ref,
                        requireEnabled: false,
                        sharedResources: res,
                        allowEmptySnapshotNameGrowth: true);
                    UiaInteropHelpers.ReleaseComReference(rebind.RootElement);
                    return (rebind.Element, rebind.IsSuccess ? ErrorCode.None : rebind.Error);
                },
                uia => UiaInteropHelpers.TryGetAliveRootElement(uia, target),
                ActionKind.Invoke,
                execution,
                textValue: null,
                desiredToggle: null,
                expectCondition: null,
                CancellationToken.None);
            Assert.False(stage2BothEmpty.Confirmed);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, stage2BothEmpty.Error);
        }
        finally
        {
            await uiaThread.InvokeAsync(uia => treeReader.ClearEventCacheOnUiaThread(uia));
        }
    }

    [Fact]
    public async Task ReadbackConfirmer_AmbiguousThenStaleViaRealVerifyAndBind_DoesNotFallbackToInvokeSuccess()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-ReadbackRealAmbiguous");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_readback_real");

        var store = new SnapshotStore();
        var verifier = new FingerprintVerifier(store);
        var treeReader = new TreeReader(store, verifier);
        var confirmer = new ReadbackConfirmer();
        using var uiaThread = new UiaThread();
        var execution = new PatternExecutionOutcome(true, true, ErrorCode.None, "invoked");

        try
        {
            ElementSnapshotSummary summary = await uiaThread.InvokeAsync((uia, res) =>
                treeReader.ReadTree(uia, target, winRef, 1, null, null, null, 150, 12, true, res, ct: CancellationToken.None).Summary);
            ObservedElement submitBtn = Assert.Single(summary.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");

            // (b) 真实 VerifyAndBind 首轮返回 ERR_AMBIGUOUS_TARGET，随后使快照失效模拟次轮 ERR_STALE_TARGET；
            // ReadbackConfirmer 必须在首轮后立刻终止轮询，绝不允许次轮走 Invoke 卸载成功回退分支。
            int pollCount = 0;
            verifier.DuplicateRuntimeIdMatchForTest = true;
            verifier.BeforeCandidateEnrichForTest = idx =>
            {
                if (idx == 1)
                {
                    throw new COMException("simulated second candidate enrich failure", unchecked((int)0x80040201));
                }
            };

            ReadbackOutcome ambiguousInvoke = await confirmer.ConfirmAsync(
                uiaThread,
                (uia, res) =>
                {
                    int currentPoll = Interlocked.Increment(ref pollCount);
                    VerifiedTargetResult rebind = verifier.VerifyAndBind(
                        uia,
                        target,
                        submitBtn.Ref,
                        requireEnabled: false,
                        sharedResources: res,
                        allowEmptySnapshotNameGrowth: true);
                    UiaInteropHelpers.ReleaseComReference(rebind.RootElement);
                    if (currentPoll == 1)
                    {
                        verifier.DuplicateRuntimeIdMatchForTest = false;
                        verifier.BeforeCandidateEnrichForTest = null;
                        store.InvalidateWindow(target);
                    }

                    return (rebind.Element, rebind.IsSuccess ? ErrorCode.None : rebind.Error);
                },
                uia => UiaInteropHelpers.TryGetAliveRootElement(uia, target),
                ActionKind.Invoke,
                execution,
                textValue: null,
                desiredToggle: null,
                expectCondition: null,
                CancellationToken.None);

            Assert.Equal(1, pollCount);
            Assert.False(ambiguousInvoke.Confirmed);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, ambiguousInvoke.Error);

            // 基线对照：若不存在歧义而真实 VerifyAndBind 因节点卸载返回 ERR_STALE_TARGET（且宿主窗口存活），Invoke 仍可正常确认成功
            ReadbackOutcome unloadedInvoke = await confirmer.ConfirmAsync(
                uiaThread,
                (uia, res) =>
                {
                    VerifiedTargetResult rebind = verifier.VerifyAndBind(
                        uia,
                        target,
                        submitBtn.Ref,
                        requireEnabled: false,
                        sharedResources: res,
                        allowEmptySnapshotNameGrowth: true);
                    UiaInteropHelpers.ReleaseComReference(rebind.RootElement);
                    return (rebind.Element, rebind.IsSuccess ? ErrorCode.None : rebind.Error);
                },
                uia => UiaInteropHelpers.TryGetAliveRootElement(uia, target),
                ActionKind.Invoke,
                execution,
                textValue: null,
                desiredToggle: null,
                expectCondition: null,
                CancellationToken.None);

            Assert.True(unloadedInvoke.Confirmed);
            Assert.Equal(ErrorCode.None, unloadedInvoke.Error);
        }
        finally
        {
            await uiaThread.InvokeAsync(uia => treeReader.ClearEventCacheOnUiaThread(uia));
        }
    }

    [Fact]
    public async Task UiaEngine_BackgroundRefresh_DoesNotResurrectIdleEvictedWindowCache()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-IdleEvictNoResurrect");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_idle_evict");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseline = await engine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ObservedElement input = Assert.Single(baseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        OperationResult setRes = await engine.ExecuteAsync(
            "op-idle-evict-set",
            winRef,
            target,
            1,
            input.Ref,
            ActionKind.SetText,
            "before-idle",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);

        engine.BackdateEventCacheLastAccessForTest(target, secondsAgo: 35.0);
        long walksBefore = engine.FullWalkCount;

        await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
        Assert.Equal(walksBefore, engine.FullWalkCount);

        // 验证底层 SubtreeEventCache.StoreOrUpdateAfterFullWalk(..., updateLastAccess: false) 也不复活缺失/过期窗口
        using var uiaThread = new UiaThread();
        var cache = new SubtreeEventCache();
        try
        {
            (ObservedElement Observed, SnapshotNodeRecord Record) node = CreateSyntheticNode("dummy", 1, target.Generation);
            await uiaThread.InvokeAsync(uia =>
            {
                cache.StoreOrUpdateAfterFullWalk(
                    uia,
                    target,
                    target.Hwnd,
                    150,
                    12,
                    [node],
                    [],
                    1,
                    preWalkStructureVersion: 1,
                    updateLastAccess: false);
            });

            Assert.False(cache.TryGetCacheStateForTest((target.Hwnd, target.Generation), out bool hasMissingEntry, out _, out _, out _));
            Assert.False(hasMissingEntry);

            await uiaThread.InvokeAsync(uia =>
            {
                cache.StoreOrUpdateAfterFullWalk(
                    uia,
                    target,
                    target.Hwnd,
                    150,
                    12,
                    [node],
                    [],
                    1,
                    preWalkStructureVersion: 1,
                    updateLastAccess: true);
            });
            cache.BackdateLastAccessForTest((target.Hwnd, target.Generation), secondsAgo: 35.0);

            await uiaThread.InvokeAsync(uia =>
            {
                cache.StoreOrUpdateAfterFullWalk(
                    uia,
                    target,
                    target.Hwnd,
                    150,
                    12,
                    [node],
                    [],
                    1,
                    preWalkStructureVersion: 2,
                    updateLastAccess: false);
            });

            Assert.False(cache.TryGetCacheStateForTest((target.Hwnd, target.Generation), out bool hasExpiredEntry, out _, out _, out _));
            Assert.False(hasExpiredEntry);
        }
        finally
        {
            await uiaThread.InvokeAsync(uia => cache.ClearAllOnUiaThread(uia));
        }
    }

    [Fact]
    public async Task Waiter_PropertyEqualsAndTextContains_HonorsCancellationDuringEvaluation()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-WaiterCancel");
        WindowIdentity target = fixture.Identity;
        using var engine = new UiaEngine(workerEpoch: 1);

        // 确保取消发生在 ReadTree 完成之后的逐元素评估循环内部（idx == 0 已进入循环，idx == 1 触发取消立即终止），
        // 且必须等待 UIA 线程工作完全退出之后再断言最大访问索引，证明循环内检查真实中断了后续迭代。
        using var propCts = new CancellationTokenSource();
        int maxPropIndex = -1;
        engine.BeforeWaiterElementEvaluateForTest = (kind, idx) =>
        {
            if (kind == "PropertyEquals")
            {
                if (idx > Volatile.Read(ref maxPropIndex))
                {
                    Volatile.Write(ref maxPropIndex, idx);
                }

                if (idx == 1)
                {
                    propCts.Cancel();
                }
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.WaitForAsync(target, WaitConditionKind.PropertyEquals, "Name", "NeverMatches-Cancel", 2000, propCts.Token));
        Assert.True(
            SpinWait.SpinUntil(
                () => engine.ActivePrimaryOpsForTest == 0 && engine.ActiveEscapeOpsForTest == 0,
                TimeSpan.FromSeconds(2)),
            $"PropertyEquals 取消后 UIA 线程工作未在预期时间内退出: primary={engine.ActivePrimaryOpsForTest}, escape={engine.ActiveEscapeOpsForTest}");
        Assert.Equal(1, Volatile.Read(ref maxPropIndex));

        using var textCts = new CancellationTokenSource();
        int maxTextIndex = -1;
        engine.BeforeWaiterElementEvaluateForTest = (kind, idx) =>
        {
            if (kind == "TextContains")
            {
                if (idx > Volatile.Read(ref maxTextIndex))
                {
                    Volatile.Write(ref maxTextIndex, idx);
                }

                if (idx == 1)
                {
                    textCts.Cancel();
                }
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.WaitForAsync(target, WaitConditionKind.TextContains, null, "NeverMatches-Cancel", 2000, textCts.Token));
        Assert.True(
            SpinWait.SpinUntil(
                () => engine.ActivePrimaryOpsForTest == 0 && engine.ActiveEscapeOpsForTest == 0,
                TimeSpan.FromSeconds(2)),
            $"TextContains 取消后 UIA 线程工作未在预期时间内退出: primary={engine.ActivePrimaryOpsForTest}, escape={engine.ActiveEscapeOpsForTest}");
        Assert.Equal(1, Volatile.Read(ref maxTextIndex));
        engine.BeforeWaiterElementEvaluateForTest = null;
        Assert.Equal(0, engine.ActivePrimaryOpsForTest);
        Assert.Equal(0, engine.ActiveEscapeOpsForTest);
    }

    [Fact]
    public async Task UiaEngine_ConcurrentEscapeAndRefreshWithDispose_DoesNotThrowUnhandledOrDeadlock()
    {
        using FixtureWpfSession fixtureA = await FixtureWpfSession.StartAsync(title: "UiaTests-DisposeRace-A");
        using FixtureWpfSession fixtureB = await FixtureWpfSession.StartAsync(title: "UiaTests-DisposeRace-B");
        WindowIdentity targetA = fixtureA.Identity;
        WindowIdentity targetB = fixtureB.Identity;
        var winRefA = new WindowRef("w_dispose_a");

        var engine = new UiaEngine(workerEpoch: 1);
        _ = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseA = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ObservedElement inputA = Assert.Single(baseA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        OperationResult setA = await engine.ExecuteAsync(
            "op-dispose-set-a",
            winRefA,
            targetA,
            1,
            inputA.Ref,
            ActionKind.SetText,
            "dispose-race",
            null,
            null,
            null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setA.Envelope.Status);

        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var escapeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgHold = new ManualResetEventSlim(false);
        using var escapeHold = new ManualResetEventSlim(false);
        int bgHook = 0;
        int escHook = 0;
        string? escapeThreadName = null;

        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHook, 1) == 0)
            {
                bgEntered.TrySetResult();
                bgHold.Wait(350);
                return;
            }

            if (win.Hwnd == targetB.Hwnd && Interlocked.Exchange(ref escHook, 1) == 0)
            {
                escapeThreadName = Thread.CurrentThread.Name;
                escapeEntered.TrySetResult();
                escapeHold.Wait(350);
            }
        };

        using var cts = new CancellationTokenSource();
        Task bgTask = engine.RefreshSubscribedCacheAsync(targetA, cts.Token);
        await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task escapeObsTask1 = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
        await escapeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("PhantomWin.Uia.Escape", escapeThreadName);
        Assert.True(engine.HasEscapeThreadForTest);
        Assert.True(engine.EscapeThreadIsAliveForTest);
        Assert.True(engine.EscapeRouteCount >= 1);

        Task escapeObsTask2 = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);

        var disposeSw = Stopwatch.StartNew();
        engine.Dispose();
        disposeSw.Stop();

        bgHold.Set();
        escapeHold.Set();
        try { await bgTask; } catch { }
        try { await escapeObsTask1; } catch (ObjectDisposedException) { } catch (OperationCanceledException) { }
        try { await escapeObsTask2; } catch (ObjectDisposedException) { } catch (OperationCanceledException) { }

        Assert.False(engine.HasEscapeThreadForTest);
        Assert.False(engine.EscapeThreadIsAliveForTest);
        Assert.True(disposeSw.ElapsedMilliseconds < 4000, $"Dispose 不应发生死锁，实际耗时 {disposeSw.ElapsedMilliseconds}ms");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None));
    }

    [Fact]
    public async Task UiaEngine_BackgroundRefresh_UpdatesCachedAtWithoutExtendingLastAccessTicks()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-LastAccessCheck");
        WindowIdentity target = fixture.Identity;
        var winRef = new WindowRef("w_last_access");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ElementSnapshotSummary baseline = await engine.ObserveTreeAsync(target, query: null, scopeElement: null, maxNodes: 150, maxDepth: 12, CancellationToken.None);
        ObservedElement input = Assert.Single(baseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedBefore, out long lastAccessBefore));

        await Task.Delay(20);
        OperationResult actRes = await engine.ExecuteAsync(
            "op-last-access",
            winRef,
            target,
            workerEpoch: 1,
            input.Ref,
            ActionKind.SetText,
            textValue: "no-access-bump",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, actRes.Envelope.Status);

        await engine.RefreshSubscribedCacheAsync(target, CancellationToken.None);
        Assert.True(engine.TryGetCacheTimestampsForTest(target, out long cachedAfter, out long lastAccessAfter));
        Assert.True(cachedAfter > cachedBefore, "后台预刷应更新 CachedAtTicks。");
        Assert.Equal(lastAccessBefore, lastAccessAfter);
    }

    [Fact]
    public async Task WorkerSupervisor_InFlightWaitFor_ConcurrentSameSessionRecycle_PreservesDispatched_AndRecovers()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-SupervisorInFlight");
        using var supervisor = new WorkerSupervisor();

        WorkerCallResult boot = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-inflight-boot", "{}");
        Assert.True(boot.Response.Success);
        int epochBefore = boot.WorkerEpoch;

        string waitPayload = FrameCodec.SerializePayload(
            new WaitForPayload(fixture.Identity, WaitConditionKind.TextContains, null, "NeverMatches-InFlight", 2000),
            PhantomWinJsonContext.Default.WaitForPayload);

        Task<WorkerCallResult> inFlightTask = supervisor.SendRequestAsync(
            IpcMethod.WaitFor,
            "op-inflight-wait",
            waitPayload,
            timeoutMs: 3000);

        await Task.Delay(120);
        await supervisor.RecycleSameSessionConcurrentlyForTestAsync(concurrency: 6);

        WorkerCallResult inFlightResult = await inFlightTask;
        Assert.False(inFlightResult.Response.Success);
        Assert.True(inFlightResult.Response.Dispatched);

        WorkerCallResult recovered = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-inflight-recover", "{}");
        Assert.True(recovered.Response.Success);
        Assert.True(recovered.WorkerEpoch > epochBefore);
    }

    [Fact]
    public async Task UiaEngine_BackgroundRefreshThread_PreservesGlobalUiaTimeouts_AndComboExpandCollapseAfterSetTextSucceeds()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-ComboAfterSetText",
            bounds: "100,100,800,600",
            dpi: "pmv2");
        using var engine = new UiaEngine(workerEpoch: 1);

        (uint connTimeout, uint transTimeout) = await engine.GetForegroundUiaTimeoutsForTestAsync();
        Assert.True(connTimeout >= UiaThread.DefaultConnectionTimeoutMs, $"ConnectionTimeout 被后台线程下调为 {connTimeout}ms");
        Assert.True(transTimeout >= UiaThread.DefaultTransactionTimeoutMs, $"TransactionTimeout 被后台线程下调为 {transTimeout}ms");

        var wref = new WindowRef("w_combo_after_set");
        ElementSnapshotSummary s1 = await engine.ObserveTreeAsync(fixture.Identity, null, null, 150, 12, CancellationToken.None);
        ObservedElement edt = Assert.Single(s1.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        ObservedElement cmb = Assert.Single(s1.Elements, e => e.Fingerprint.Name == "下拉框" && e.Fingerprint.ControlType == "ComboBox");

        OperationResult setRes = await engine.ExecuteAsync("op-set", wref, fixture.Identity, 1, edt.Ref, ActionKind.SetText, "concurrent-ok", null, null, null, CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);
        await engine.RefreshSubscribedCacheAsync(fixture.Identity, CancellationToken.None);

        OperationResult expRes = await engine.ExecuteAsync("op-exp", wref, fixture.Identity, 1, cmb.Ref, ActionKind.Expand, null, null, null, null, CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, expRes.Envelope.Status);

        using var bgCts = new CancellationTokenSource();
        Task bgTask = engine.RefreshSubscribedCacheAsync(fixture.Identity, bgCts.Token);
        await Task.Delay(100);
        bgCts.Cancel();

        OperationResult colRes = await engine.ExecuteAsync("op-col", wref, fixture.Identity, 1, cmb.Ref, ActionKind.Collapse, null, null, null, null, CancellationToken.None);
        try { await bgTask; } catch { }
        Assert.True(
            colRes.Envelope.Status == OperationStatus.Ok,
            $"Collapse 不应被后台线程拖垮超时: {colRes.Envelope.Status}/{colRes.Envelope.Reason}: {colRes.Postcondition}");
    }

    private static WindowIdentity CreateSyntheticIdentity(long hwnd, long generation) =>
        new(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 4321,
            ProcessStartTimeUtcTicks: 638900000000000000L,
            Hwnd: hwnd,
            Generation: generation,
            HostEpoch: 1);

    private static (ObservedElement Observed, SnapshotNodeRecord Record) CreateSyntheticNode(
        string name,
        int index,
        long generation)
    {
        var elRef = new ElementRef(1, index);
        var fp = new ElementFingerprint(
            RuntimeId: [42, index],
            ControlType: "Button",
            AutomationId: $"btn_{index}",
            Name: name,
            AncestorPathHash: $"hash_{index}",
            WindowGeneration: generation,
            Bounds: new ScreenRect(0, 0, 100, 30));

        var obs = new ObservedElement(elRef, fp, true, false, false, [ActionKind.Invoke], null);
        var rec = new SnapshotNodeRecord(
            elRef,
            fp,
            fp.RuntimeId,
            false,
            true,
            false,
            [new AncestorStep("Button", fp.AutomationId, fp.Name, 0)],
            [ActionKind.Invoke],
            null,
            "Button",
            "WPF");
        return (obs, rec);
    }

    private sealed class FixtureWpfSession : IDisposable
    {
        private readonly string _workDir;
        private readonly string _stopFile;
        private readonly Process _process;

        private FixtureWpfSession(string workDir, string stopFile, Process process, WindowIdentity identity)
        {
            _workDir = workDir;
            _stopFile = stopFile;
            _process = process;
            Identity = identity;
        }

        public WindowIdentity Identity { get; }

        public static async Task<FixtureWpfSession> StartAsync(
            string? title = null,
            string bounds = "-2400,-2400,520,400",
            string? dpi = null)
        {
            string exe = ResolveFixtureWpfExe();
            string workDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.UiaTests.{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);

            string readyFile = Path.Combine(workDir, "wpf.ready.json");
            string stopFile = Path.Combine(workDir, "wpf.stop");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? workDir
            };
            if (!string.IsNullOrWhiteSpace(title))
            {
                psi.ArgumentList.Add("--title");
                psi.ArgumentList.Add(title);
            }
            psi.ArgumentList.Add("--ready-file");
            psi.ArgumentList.Add(readyFile);
            psi.ArgumentList.Add("--stop-file");
            psi.ArgumentList.Add(stopFile);
            if (!string.IsNullOrWhiteSpace(dpi))
            {
                psi.ArgumentList.Add("--dpi");
                psi.ArgumentList.Add(dpi);
            }
            psi.ArgumentList.Add("--state");
            psi.ArgumentList.Add("normal");
            psi.ArgumentList.Add("--bounds");
            psi.ArgumentList.Add(bounds);
            psi.ArgumentList.Add("--behavior");
            psi.ArgumentList.Add("none");

            Process proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Fixture.Wpf.exe");

            try
            {
                long hwnd = await WaitForReadyHwndAsync(proc, readyFile, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(hwnd, hostEpoch: 1, generation: 1);
                if (identity is null)
                {
                    throw new InvalidOperationException($"无法解析 Fixture.Wpf 窗口身份 (Hwnd=0x{hwnd:X})。");
                }

                return new FixtureWpfSession(workDir, stopFile, proc, identity);
            }
            catch
            {
                TryStopAndKill(proc, stopFile);
                proc.Dispose();
                TryDeleteDirectory(workDir);
                throw;
            }
        }

        private static async Task<long> WaitForReadyHwndAsync(Process proc, string readyFile, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException($"Fixture.Wpf.exe 提前退出 (ExitCode={proc.ExitCode})。");
                }

                if (File.Exists(readyFile))
                {
                    try
                    {
                        string json = await File.ReadAllTextAsync(readyFile).ConfigureAwait(false);
                        using JsonDocument doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("hwnd", out JsonElement hwndElem) &&
                            hwndElem.TryGetInt64(out long hwnd) &&
                            hwnd != 0)
                        {
                            return hwnd;
                        }
                    }
                    catch
                    {
                    }
                }

                await Task.Delay(25).ConfigureAwait(false);
            }

            throw new TimeoutException($"等待 Fixture.Wpf ReadyFile 超时: {readyFile}");
        }

        private static string ResolveFixtureWpfExe()
        {
            string repoRoot = TestRepoLocator.FindRepoRoot();
            string releaseExe = Path.Combine(
                repoRoot,
                "tests",
                "Fixtures",
                "Fixture.Wpf",
                "bin",
                "Release",
                "net10.0-windows10.0.26100.0",
                "Fixture.Wpf.exe");
            if (File.Exists(releaseExe))
            {
                return releaseExe;
            }

            string debugExe = Path.Combine(
                repoRoot,
                "tests",
                "Fixtures",
                "Fixture.Wpf",
                "bin",
                "Debug",
                "net10.0-windows10.0.26100.0",
                "Fixture.Wpf.exe");
            if (File.Exists(debugExe))
            {
                return debugExe;
            }

            throw new FileNotFoundException($"找不到测试夹具 Fixture.Wpf.exe: {releaseExe}");
        }

        public void Dispose()
        {
            TryStopAndKill(_process, _stopFile);
            _process.Dispose();
            TryDeleteDirectory(_workDir);
        }

        private static void TryStopAndKill(Process proc, string stopFile)
        {
            try
            {
                File.WriteAllText(stopFile, "stop");
            }
            catch
            {
            }

            try
            {
                if (!proc.HasExited && !proc.WaitForExit(3000))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void MatchSnapshotElementStrict_OutOfSnapshotAndDuplicateRuntimeId_NeverLeakPlaceholderRef()
    {
        var windowButtonS1E1 = new ObservedElement(
            Ref: new ElementRef(1, 1),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 1],
                ControlType: "Button",
                AutomationId: "btnDelete",
                Name: "删除",
                AncestorPathHash: "h1",
                WindowGeneration: 1,
                Bounds: new ScreenRect(10, 10, 80, 40)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        // 1. 实时命中一个被快照截断的“确定”按钮（ExtractCachedNode 曾填充内部占位 Ref(1,1)），必须返回 NotInSnapshot 且为 null
        var truncatedOkProbed = new ObservedElement(
            Ref: new ElementRef(1, 1),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 99],
                ControlType: "Button",
                AutomationId: "btnOk",
                Name: "确定",
                AncestorPathHash: "h2",
                WindowGeneration: 1,
                Bounds: new ScreenRect(120, 10, 200, 40)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        UiaEngine.UiaSnapshotMatchOutcome outOfSnapshot = UiaEngine.MatchSnapshotElementStrict(
            truncatedOkProbed,
            [windowButtonS1E1]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.NotInSnapshot, outOfSnapshot.Kind);
        Assert.Null(outOfSnapshot.Element);

        // 2. 快照内存在重复 RuntimeId 时，必须判为 Ambiguous 且不返回首个元素
        ObservedElement dupA = truncatedOkProbed with { Ref = new ElementRef(2, 3) };
        ObservedElement dupB = truncatedOkProbed with { Ref = new ElementRef(2, 4) };
        UiaEngine.UiaSnapshotMatchOutcome dupOutcome = UiaEngine.MatchSnapshotElementStrict(
            truncatedOkProbed,
            [windowButtonS1E1, dupA, dupB]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.Ambiguous, dupOutcome.Kind);
        Assert.Null(dupOutcome.Element);

        // 3. 真实存在的 s1:e1（当且仅当唯一命中快照节点）才允许返回该真实快照元素
        ObservedElement realS1E1Probed = windowButtonS1E1 with { Ref = new ElementRef(1, 1) };
        UiaEngine.UiaSnapshotMatchOutcome realMatch = UiaEngine.MatchSnapshotElementStrict(
            realS1E1Probed,
            [windowButtonS1E1]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.UniqueMatch, realMatch.Kind);
        Assert.Equal(new ElementRef(1, 1), realMatch.Element!.Ref);
        Assert.Equal("删除", realMatch.Element.Fingerprint.Name);
    }

    [Fact]
    public async Task WorkerRunFrameLoop_OversizedResponseExceeding16MiB_ReturnsBoundedErrorAndStaysAlive()
    {
        using var inputStream = new MemoryStream();
        using var outputStream = new MemoryStream();

        var bigReq = new IpcRequest("req-big", "op-big", IpcMethod.CaptureFrame, 5000, "{}");
        var pingReq = new IpcRequest("req-ping", "op-ping", IpcMethod.Ping, 5000, "{}");

        await FrameCodec.WriteFrameAsync(inputStream, bigReq, PhantomWinJsonContext.Default.IpcRequest, CancellationToken.None);
        await FrameCodec.WriteFrameAsync(inputStream, pingReq, PhantomWinJsonContext.Default.IpcRequest, CancellationToken.None);
        inputStream.Position = 0;

        string oversizedPayload = new string('A', FrameCodec.MaxFrameBytes + 1024);

        await PhantomWin.Worker.Program.RunFrameLoopAsync(
            inputStream,
            outputStream,
            (req, _) =>
            {
                if (req.Method == IpcMethod.CaptureFrame)
                {
                    return Task.FromResult(new IpcResponse(
                        req.RequestId,
                        Success: true,
                        Error: ErrorCode.None,
                        ErrorMessage: null,
                        Dispatched: true,
                        PayloadJson: oversizedPayload));
                }

                return Task.FromResult(new IpcResponse(
                    req.RequestId,
                    Success: true,
                    Error: ErrorCode.None,
                    ErrorMessage: null,
                    Dispatched: true,
                    PayloadJson: "{\"pong\":true}"));
            },
            CancellationToken.None);

        outputStream.Position = 0;
        IpcResponse? first = await FrameCodec.ReadFrameAsync(outputStream, PhantomWinJsonContext.Default.IpcResponse, CancellationToken.None);
        IpcResponse? second = await FrameCodec.ReadFrameAsync(outputStream, PhantomWinJsonContext.Default.IpcResponse, CancellationToken.None);

        Assert.NotNull(first);
        Assert.Equal("req-big", first!.RequestId);
        Assert.False(first.Success);
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, first.Error);
        Assert.Null(first.PayloadJson);

        Assert.NotNull(second);
        Assert.Equal("req-ping", second!.RequestId);
        Assert.True(second.Success);
        Assert.Equal("{\"pong\":true}", second.PayloadJson);
    }

    [Fact]
    public async Task WorkerBindUniqueQueryHits_DuplicateOcrTextOrMultipleUiaMatches_RejectsWithErrAmbiguousTarget()
    {
        var geometry = new PhantomWin.Contracts.Geometry.FrameGeometry(
            FrameId: "f-q1",
            WindowRef: new WindowRef("w-q1"),
            GeometryVersion: 1,
            ExtFrameBounds: new PhantomWin.Contracts.Geometry.ScreenRect(0, 0, 800, 600),
            ClientOrigin: new PhantomWin.Contracts.Geometry.ScreenPx(0, 0),
            ContentSize: new PhantomWin.Contracts.Geometry.PixelSize(800, 600),
            CropOrigin: new PhantomWin.Contracts.Geometry.FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

        var bgra = new PhantomWin.Capture.CapturedBgraFrame(
            Geometry: geometry,
            Border: BorderStatus.None,
            Trust: FrameTrust.Trusted,
            BgraPixels: new byte[4],
            Width: 1,
            Height: 1,
            FrameHash: "sha256-test",
            Freshness: PhantomWin.Capture.FrameFreshnessStatus.FreshFrame,
            DirtyRegionCount: 1);

        var btnA = new ObservedElement(
            new ElementRef(1, 1),
            new ElementFingerprint([1, 1], "Button", "ok1", "确定", "h1", 1, new PhantomWin.Contracts.Geometry.ScreenRect(100, 100, 180, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        var btnB = new ObservedElement(
            new ElementRef(1, 2),
            new ElementFingerprint([1, 2], "Button", "ok2", "确定", "h2", 1, new PhantomWin.Contracts.Geometry.ScreenRect(100, 220, 180, 260)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        var hit1 = new PhantomWin.Ocr.OcrLineHit("确定", "确 定", new PhantomWin.Contracts.Geometry.FramePx(110, 110), new PhantomWin.Contracts.Geometry.FramePx(170, 130), []);
        var hit2 = new PhantomWin.Ocr.OcrLineHit("确定", "确 定", new PhantomWin.Contracts.Geometry.FramePx(110, 230), new PhantomWin.Contracts.Geometry.FramePx(170, 250), []);

        var mapper = new PhantomWin.Ocr.OcrToElementMapper();

        // 1. 同文案两个不同位置按钮全部匹配 query="确定" -> 全部拒绝且报 ERR_AMBIGUOUS_TARGET
        IReadOnlyList<PhantomWin.Ocr.OcrBoundTarget> multiOcrRejected = await PhantomWin.Worker.VisionObservationService.BindUniqueQueryHitsAsync(
            normalizedQuery: "确定",
            matchedHits: [hit1, hit2],
            bgra: bgra,
            snapshotElements: [btnA, btnB],
            ocrMapper: mapper,
            elementFromPointAsync: (pt, _) => Task.FromResult<ObservedElement?>(pt.Y < 180 ? btnA : btnB),
            expectedWindowGeneration: 1,
            ct: CancellationToken.None);

        Assert.Equal(2, multiOcrRejected.Count);
        Assert.All(multiOcrRejected, t =>
        {
            Assert.False(t.IsActionable);
            Assert.Null(t.Target);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, t.ErrorCode);
            Assert.Equal(PhantomWin.Ocr.OcrBindingRejectionReason.TextAmbiguity, t.RejectionReason);
        });

        // 2. OCR 仅识别出一个“确定”，但 UIA 快照内存在两个同文案可用按钮 -> 同样按文本歧义拒收
        IReadOnlyList<PhantomWin.Ocr.OcrBoundTarget> multiUiaRejected = await PhantomWin.Worker.VisionObservationService.BindUniqueQueryHitsAsync(
            normalizedQuery: "确定",
            matchedHits: [hit1],
            bgra: bgra,
            snapshotElements: [btnA, btnB],
            ocrMapper: mapper,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(btnA),
            expectedWindowGeneration: 1,
            ct: CancellationToken.None);

        PhantomWin.Ocr.OcrBoundTarget singleMultiUia = Assert.Single(multiUiaRejected);
        Assert.False(singleMultiUia.IsActionable);
        Assert.Null(singleMultiUia.Target);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, singleMultiUia.ErrorCode);
        Assert.Equal(PhantomWin.Ocr.OcrBindingRejectionReason.TextAmbiguity, singleMultiUia.RejectionReason);
    }

    [Fact]
    public void SubtreeEventCache_HasLiveValueDiverged_DetectsValueAndStateChanges()
    {
        var fp = new ElementFingerprint([1, 1], "Edit", "txt", "输入框", "h1", 1, new ScreenRect(0, 0, 100, 30));
        var baseline = new ObservedElement(new ElementRef(1, 1), fp, true, false, false, [ActionKind.SetText], SafeValuePreview: "alpha");
        var unchanged = baseline with { };
        var valueChanged = baseline with { SafeValuePreview = "beta" };
        var enabledChanged = baseline with { IsEnabled = false };

        Assert.False(SubtreeEventCache.HasLiveValueDiverged(baseline, unchanged));
        Assert.True(SubtreeEventCache.HasLiveValueDiverged(baseline, valueChanged));
        Assert.True(SubtreeEventCache.HasLiveValueDiverged(baseline, enabledChanged));
    }

    [Fact]
    public async Task UiaEngine_EventDrivenSubtreeCache_ExternalEditBeforeEvent_NeverReturnsMixedSnapshot()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(title: "UiaTests-SyncLabelOnInput-ExternalEdit");
        WindowIdentity target = fixture.Identity;
        var windowRef = new WindowRef("w_ext_edit");

        using var observerEngine = new UiaEngine(workerEpoch: 1);
        using var externalMutator = new UiaEngine(workerEpoch: 2);

        _ = await observerEngine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        _ = await observerEngine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary extBaseline = await externalMutator.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
        ObservedElement extInput = Assert.Single(extBaseline.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");

        for (int i = 0; i < 3; i++)
        {
            string val = $"ext-val-{i}";
            OperationResult setRes = await externalMutator.ExecuteAsync(
                $"op-ext-{i}",
                windowRef,
                target,
                workerEpoch: 2,
                extInput.Ref,
                ActionKind.SetText,
                textValue: val,
                desiredToggle: null,
                scrollH: null,
                scrollV: null,
                CancellationToken.None);
            Assert.Equal(OperationStatus.Ok, setRes.Envelope.Status);

            ElementSnapshotSummary obs = await observerEngine.ObserveTreeAsync(target, null, null, 150, 12, CancellationToken.None);
            ObservedElement obsInput = Assert.Single(obs.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
            Assert.Equal(val, obsInput.SafeValuePreview);
            Assert.Single(obs.Elements, e => e.Fingerprint.Name == $"input:{val}" && e.Fingerprint.ControlType == "Text");
        }
    }

    [Fact]
    public async Task UiaEngine_EscapeThreadColdStart_DoesNotHoldRouteLockAndSupportsCancellation()
    {
        using FixtureWpfSession fixtureA = await FixtureWpfSession.StartAsync(title: "UiaTests-EscapeInitLock-A");
        using FixtureWpfSession fixtureB = await FixtureWpfSession.StartAsync(title: "UiaTests-EscapeInitLock-B");
        WindowIdentity targetA = fixtureA.Identity;
        WindowIdentity targetB = fixtureB.Identity;
        var winRefA = new WindowRef("w_initlock_a");

        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseA = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ObservedElement inputA = Assert.Single(baseA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        OperationResult dirtyA = await engine.ExecuteAsync(
            "op-dirty-lock-a",
            winRefA,
            targetA,
            workerEpoch: 1,
            inputA.Ref,
            ActionKind.SetText,
            textValue: "dirty-a",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, dirtyA.Envelope.Status);

        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgRelease = new ManualResetEventSlim(false);
        int bgHooked = 0;
        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHooked, 1) == 0)
            {
                bgEntered.TrySetResult();
                bgRelease.Wait(TimeSpan.FromSeconds(15));
            }
        };

        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factoryRelease = new ManualResetEventSlim(false);
        engine.EscapeThreadFactoryForTest = () =>
        {
            factoryEntered.TrySetResult();
            factoryRelease.Wait(TimeSpan.FromSeconds(15));
            return new UiaThread(UiaThread.DefaultConnectionTimeoutMs, UiaThread.DefaultTransactionTimeoutMs, "PhantomWin.Uia.Escape.Test");
        };

        try
        {
            Task bgTask = engine.RefreshSubscribedCacheAsync(targetA, CancellationToken.None);
            await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var cancelB = new CancellationTokenSource();
            Task<ElementSnapshotSummary> canceledEscape = engine.ObserveTreeAsync(targetB, null, null, 150, 12, cancelB.Token);
            await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 逃生线程冷启动阻塞期间，_routeLock 未被持有：可立即读取活跃槽位计数而不死锁
            Assert.Equal(1, engine.ActiveEscapeOpsForTest);

            // 取消等待方应立即取消并释放槽位，同时后台工厂放行后后续逃生请求仍能复用成功
            cancelB.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledEscape.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);

            factoryRelease.Set();
            ElementSnapshotSummary obsB = await engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
            Assert.Contains(obsB.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");
            Assert.True(engine.HasEscapeThreadForTest);

            bgRelease.Set();
            await bgTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, engine.ActivePrimaryOpsForTest);
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);
        }
        finally
        {
            factoryRelease.Set();
            bgRelease.Set();
            engine.BeforeTreeNodeDequeueForTest = null;
            engine.EscapeThreadFactoryForTest = null;
        }
    }

    [Fact]
    public async Task UiaEngine_EscapeRouteException_DoesNotDoubleDecrementActiveEscapeOps()
    {
        using FixtureWpfSession fixtureA = await FixtureWpfSession.StartAsync(title: "UiaTests-EscapeDoubleRelease-A");
        using FixtureWpfSession fixtureB = await FixtureWpfSession.StartAsync(title: "UiaTests-EscapeDoubleRelease-B");
        WindowIdentity targetA = fixtureA.Identity;
        WindowIdentity targetB = fixtureB.Identity;
        var winRefA = new WindowRef("w_dblrel_a");
        using var engine = new UiaEngine(workerEpoch: 1);

        _ = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ElementSnapshotSummary baseA = await engine.ObserveTreeAsync(targetA, null, null, 150, 12, CancellationToken.None);
        ObservedElement inputA = Assert.Single(baseA.Elements, e => e.Fingerprint.Name == "输入框" && e.Fingerprint.ControlType == "Edit");
        OperationResult dirtyA = await engine.ExecuteAsync(
            "op-dirty-dblrel-a",
            winRefA,
            targetA,
            workerEpoch: 1,
            inputA.Ref,
            ActionKind.SetText,
            textValue: "dirty-dblrel",
            desiredToggle: null,
            scrollH: null,
            scrollV: null,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, dirtyA.Envelope.Status);

        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bgRelease = new ManualResetEventSlim(false);
        var secondEscapeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondEscapeRelease = new ManualResetEventSlim(false);
        int bgHooked = 0;
        int targetBCalls = 0;

        engine.BeforeTreeNodeDequeueForTest = (win, _) =>
        {
            if (win.Hwnd == targetA.Hwnd && Interlocked.Exchange(ref bgHooked, 1) == 0)
            {
                bgEntered.TrySetResult();
                bgRelease.Wait(TimeSpan.FromSeconds(15));
                return;
            }

            if (win.Hwnd == targetB.Hwnd)
            {
                int call = Interlocked.Increment(ref targetBCalls);
                if (call == 1)
                {
                    throw new InvalidOperationException("simulated escape route failure");
                }

                if (call == 2)
                {
                    secondEscapeEntered.TrySetResult();
                    secondEscapeRelease.Wait(TimeSpan.FromSeconds(15));
                }
            }
        };

        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factoryRelease = new ManualResetEventSlim(false);
        engine.EscapeThreadFactoryForTest = () =>
        {
            factoryEntered.TrySetResult();
            factoryRelease.Wait(TimeSpan.FromSeconds(15));
            return new UiaThread(UiaThread.DefaultConnectionTimeoutMs, UiaThread.DefaultTransactionTimeoutMs, "PhantomWin.Uia.Escape.DoubleReleaseTest");
        };

        try
        {
            Task bgTask = engine.RefreshSubscribedCacheAsync(targetA, CancellationToken.None);
            await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 两个针对同一窗口 targetB 的请求同时经过逃生冷启动路径
            Task<ElementSnapshotSummary> escape1 = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
            await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<ElementSnapshotSummary> escape2 = engine.ObserveTreeAsync(targetB, null, null, 150, 12, CancellationToken.None);
            Assert.Equal(2, engine.ActiveEscapeOpsForTest);

            factoryRelease.Set();

            // 无论哪一个逃生任务先抢到逃生线程并抛出异常，都绝不能重复释放槽位把第二个仍活跃的逃生操作计数归零
            Task<ElementSnapshotSummary> firstCompleted = await Task.WhenAny(escape1, escape2).WaitAsync(TimeSpan.FromSeconds(5));
            Task<ElementSnapshotSummary> remaining = ReferenceEquals(firstCompleted, escape1) ? escape2 : escape1;
            await Assert.ThrowsAsync<InvalidOperationException>(() => firstCompleted);
            await secondEscapeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, engine.ActiveEscapeOpsForTest);

            secondEscapeRelease.Set();
            ElementSnapshotSummary obsB = await remaining.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(obsB.Elements, e => e.Fingerprint.Name == "提交" && e.Fingerprint.ControlType == "Button");
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);

            bgRelease.Set();
            await bgTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, engine.ActivePrimaryOpsForTest);
            Assert.Equal(0, engine.ActiveEscapeOpsForTest);
        }
        finally
        {
            factoryRelease.Set();
            secondEscapeRelease.Set();
            bgRelease.Set();
            engine.BeforeTreeNodeDequeueForTest = null;
            engine.EscapeThreadFactoryForTest = null;
        }
    }

    private static async Task<ElementSnapshotSummary> ObserveUntilEventCacheFastPathHitAsync(
        UiaEngine engine,
        WindowIdentity target,
        int maxAttempts = 6)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            long hitsBefore = engine.EventCacheFastPathHitCount;
            long walksBefore = engine.FullWalkCount;
            ElementSnapshotSummary obs = await engine.ObserveTreeAsync(
                target,
                query: null,
                scopeElement: null,
                maxNodes: 150,
                maxDepth: 12,
                CancellationToken.None);
            if (engine.EventCacheFastPathHitCount == hitsBefore + 1 && engine.FullWalkCount == walksBefore)
            {
                return obs;
            }

            await Task.Delay(30);
        }

        Assert.Fail($"连续 {maxAttempts} 次 ObserveTreeAsync 均未命中事件缓存快路径（FastPathHitCount={engine.EventCacheFastPathHitCount}, FullWalkCount={engine.FullWalkCount}）。");
        throw new InvalidOperationException("unreachable");
    }
}
