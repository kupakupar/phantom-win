using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Probe.Matrix;

internal sealed record UiaTreeProbeOutcome(
    bool Success,
    int NodeCount,
    int InteractiveCount,
    string? CountLabelText,
    double DurationMs,
    string? Error);

internal sealed record UiaPatternProbeOutcome(
    bool Supported,
    bool Success,
    string Detail,
    double DurationMs);

internal sealed unsafe class UiaProbeClient : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private IUIAutomation2? _uia;
    private Exception? _initError;
    private readonly ManualResetEventSlim _ready = new(false);
    private bool _disposed;

    public UiaProbeClient()
    {
        _thread = new Thread(ThreadProc)
        {
            IsBackground = true,
            Name = "PhantomWin.Probe.UiaMta"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _ready.Wait();
        if (_initError is not null)
        {
            throw new InvalidOperationException("初始化 Probe COM MTA UIA 线程失败。", _initError);
        }
    }

    private void ThreadProc()
    {
        bool comInit = false;
        try
        {
            HRESULT hr = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED);
            comInit = hr.Succeeded;

            Guid clsid = typeof(CUIAutomation8).GUID;
            Guid iid = typeof(IUIAutomation2).GUID;
            HRESULT hrCreate = PInvoke.CoCreateInstance(in clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, out _uia);
            if (hrCreate.Failed || _uia is null)
            {
                throw Marshal.GetExceptionForHR(hrCreate.Value) ?? new COMException("CoCreateInstance(CUIAutomation8) 失败", hrCreate.Value);
            }

            _uia.AutoSetFocus = false;
            _uia.ConnectionTimeout = 1000;
            _uia.TransactionTimeout = 3000;
        }
        catch (Exception ex)
        {
            _initError = ex;
        }
        finally
        {
            _ready.Set();
        }

        if (_initError is not null)
        {
            return;
        }

        try
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }
        finally
        {
            if (_uia is not null)
            {
                try
                {
                    _ = Marshal.FinalReleaseComObject(_uia);
                }
                catch
                {
                }

                _uia = null;
            }

            if (comInit)
            {
                PInvoke.CoUninitialize();
            }
        }
    }

    public T InvokeOnMta<T>(Func<IUIAutomation2, T> func)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var done = new ManualResetEventSlim(false);
        T? result = default;
        Exception? error = null;

        _queue.Add(() =>
        {
            try
            {
                result = func(_uia!);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();
        if (error is not null)
        {
            throw error;
        }

        return result!;
    }

    public UiaTreeProbeOutcome InspectTree(long hwnd)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return InvokeOnMta(uia =>
            {
                IUIAutomationElement root = uia.ElementFromHandle(new HWND((nint)hwnd));
                IUIAutomationCacheRequest cache = uia.CreateCacheRequest();
                cache.AddProperty(UIA_PROPERTY_ID.UIA_NamePropertyId);
                cache.AddProperty(UIA_PROPERTY_ID.UIA_ControlTypePropertyId);
                cache.AddProperty(UIA_PROPERTY_ID.UIA_IsEnabledPropertyId);
                cache.AddProperty(UIA_PROPERTY_ID.UIA_IsControlElementPropertyId);
                cache.TreeScope = TreeScope.TreeScope_Element;

                IUIAutomationCondition trueCond = uia.CreateTrueCondition();
                IUIAutomationElementArray arr = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, trueCond, cache);
                int count = arr.Length;
                int interactive = 0;
                string? countLabel = null;

                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement el = arr.GetElement(i);
                    UIA_CONTROLTYPE_ID ct = el.CachedControlType;
                    string name = ReadAndFreeBstr(el.CachedName);
                    if (ct is UIA_CONTROLTYPE_ID.UIA_ButtonControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_EditControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_CheckBoxControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_ComboBoxControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_ListItemControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_ScrollBarControlTypeId)
                    {
                        interactive++;
                    }

                    if (name.StartsWith("count:", StringComparison.Ordinal))
                    {
                        countLabel = name;
                    }
                }

                sw.Stop();
                return new UiaTreeProbeOutcome(true, count, interactive, countLabel, sw.Elapsed.TotalMilliseconds, null);
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new UiaTreeProbeOutcome(false, 0, 0, null, sw.Elapsed.TotalMilliseconds, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public UiaPatternProbeOutcome ExecuteFixturePattern(long hwnd, ActionKind action, string? textValue = "后台测试🚀")
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return InvokeOnMta(uia =>
            {
                IUIAutomationElement root = uia.ElementFromHandle(new HWND((nint)hwnd));
                switch (action)
                {
                    case ActionKind.Invoke:
                    {
                        IUIAutomationElement? btn = FindByControlTypeAndName(uia, root, UIA_CONTROLTYPE_ID.UIA_ButtonControlTypeId, "提交");
                        if (btn is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "未找到 Button '提交'", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = btn.GetCurrentPattern(UIA_PATTERN_ID.UIA_InvokePatternId) as IUIAutomationInvokePattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "Button '提交' 不支持 InvokePattern", sw.Elapsed.TotalMilliseconds);
                        }

                        string before = FindCountLabel(uia, root) ?? "count:?";
                        pattern.Invoke();
                        Thread.Sleep(50);
                        string after = FindCountLabel(uia, root) ?? "count:?";
                        bool ok = !string.Equals(before, after, StringComparison.Ordinal) || after != "count:0";
                        return new UiaPatternProbeOutcome(true, ok, $"{before} -> {after}", sw.Elapsed.TotalMilliseconds);
                    }

                    case ActionKind.SetText:
                    {
                        IUIAutomationElement? edit = FindEditableNonPasswordEdit(uia, root);
                        if (edit is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "未找到非密码 Edit 控件", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = edit.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) as IUIAutomationValuePattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "Edit 不支持 ValuePattern", sw.Elapsed.TotalMilliseconds);
                        }

                        string desired = textValue ?? "后台测试🚀";
                        fixed (char* pVal = desired)
                        {
                            BSTR bstr = PInvoke.SysAllocString(new PCWSTR(pVal));
                            try
                            {
                                pattern.SetValue(bstr);
                            }
                            finally
                            {
                                PInvoke.SysFreeString(bstr);
                            }
                        }

                        string actual = ReadAndFreeBstr(pattern.CurrentValue);
                        bool ok = string.Equals(actual, desired, StringComparison.Ordinal);
                        return new UiaPatternProbeOutcome(true, ok, $"readback='{actual}'", sw.Elapsed.TotalMilliseconds);
                    }

                    case ActionKind.Toggle:
                    {
                        IUIAutomationElement? chk = FindByControlTypeAndName(uia, root, UIA_CONTROLTYPE_ID.UIA_CheckBoxControlTypeId, "启用选项");
                        if (chk is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "未找到 CheckBox '启用选项'", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = chk.GetCurrentPattern(UIA_PATTERN_ID.UIA_TogglePatternId) as IUIAutomationTogglePattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "CheckBox 不支持 TogglePattern", sw.Elapsed.TotalMilliseconds);
                        }

                        ToggleState before = pattern.CurrentToggleState;
                        pattern.Toggle();
                        Thread.Sleep(30);
                        ToggleState after = pattern.CurrentToggleState;
                        return new UiaPatternProbeOutcome(true, before != after, $"{before} -> {after}", sw.Elapsed.TotalMilliseconds);
                    }

                    case ActionKind.Select:
                    {
                        IUIAutomationElement? item = FindByControlTypeAndName(uia, root, UIA_CONTROLTYPE_ID.UIA_ListItemControlTypeId, "项目2");
                        if (item is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "未找到 ListItem '项目2'", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = item.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) as IUIAutomationSelectionItemPattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "ListItem 不支持 SelectionItemPattern", sw.Elapsed.TotalMilliseconds);
                        }

                        pattern.Select();
                        Thread.Sleep(30);
                        bool selected = pattern.CurrentIsSelected;
                        return new UiaPatternProbeOutcome(true, selected, $"IsSelected={selected}", sw.Elapsed.TotalMilliseconds);
                    }

                    case ActionKind.Expand:
                    case ActionKind.Collapse:
                    {
                        IUIAutomationElement? cmb = FindByControlTypeAndName(uia, root, UIA_CONTROLTYPE_ID.UIA_ComboBoxControlTypeId, null);
                        if (cmb is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "未找到 ComboBox", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = cmb.GetCurrentPattern(UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) as IUIAutomationExpandCollapsePattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "ComboBox 不支持 ExpandCollapsePattern", sw.Elapsed.TotalMilliseconds);
                        }

                        pattern.Expand();
                        Thread.Sleep(60);
                        ExpandCollapseState expandedState = pattern.CurrentExpandCollapseState;
                        pattern.Collapse();
                        Thread.Sleep(30);
                        ExpandCollapseState collapsedState = pattern.CurrentExpandCollapseState;
                        bool ok = expandedState is ExpandCollapseState.ExpandCollapseState_Expanded or ExpandCollapseState.ExpandCollapseState_PartiallyExpanded;
                        return new UiaPatternProbeOutcome(true, ok, $"expand={expandedState}, collapse={collapsedState}", sw.Elapsed.TotalMilliseconds);
                    }

                    case ActionKind.Scroll:
                    {
                        IUIAutomationElement? scrollEl = FindScrollablePane(uia, root);
                        if (scrollEl is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "无支持 ScrollPattern 的滚动容器", sw.Elapsed.TotalMilliseconds);
                        }

                        var pattern = scrollEl.GetCurrentPattern(UIA_PATTERN_ID.UIA_ScrollPatternId) as IUIAutomationScrollPattern;
                        if (pattern is null)
                        {
                            return new UiaPatternProbeOutcome(false, false, "容器未返回 ScrollPattern", sw.Elapsed.TotalMilliseconds);
                        }

                        if (!pattern.CurrentVerticallyScrollable)
                        {
                            return new UiaPatternProbeOutcome(false, false, "VerticallyScrollable=false", sw.Elapsed.TotalMilliseconds);
                        }

                        double before = pattern.CurrentVerticalScrollPercent;
                        pattern.SetScrollPercent(-1, 50.0);
                        Thread.Sleep(30);
                        double after = pattern.CurrentVerticalScrollPercent;
                        bool ok = Math.Abs(after - before) > 1.0 || Math.Abs(after - 50.0) < 5.0;
                        return new UiaPatternProbeOutcome(true, ok, $"scrollY: {before:F1}% -> {after:F1}%", sw.Elapsed.TotalMilliseconds);
                    }

                    default:
                        return new UiaPatternProbeOutcome(false, false, $"未支持动作 {action}", sw.Elapsed.TotalMilliseconds);
                }
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new UiaPatternProbeOutcome(true, false, $"{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}", sw.Elapsed.TotalMilliseconds);
        }
    }

    private static IUIAutomationElement? FindByControlTypeAndName(
        IUIAutomation2 uia,
        IUIAutomationElement root,
        UIA_CONTROLTYPE_ID controlType,
        string? name)
    {
        IUIAutomationCondition cond = uia.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)controlType);
        if (!string.IsNullOrEmpty(name))
        {
            IUIAutomationCondition nameCond = uia.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_NamePropertyId, name);
            cond = uia.CreateAndCondition(cond, nameCond);
        }

        return root.FindFirst(TreeScope.TreeScope_Descendants, cond);
    }

    private static IUIAutomationElement? FindEditableNonPasswordEdit(IUIAutomation2 uia, IUIAutomationElement root)
    {
        IUIAutomationCondition cond = uia.CreatePropertyCondition(
            UIA_PROPERTY_ID.UIA_ControlTypePropertyId,
            (int)UIA_CONTROLTYPE_ID.UIA_EditControlTypeId);
        IUIAutomationElementArray arr = root.FindAll(TreeScope.TreeScope_Descendants, cond);
        for (int i = 0; i < arr.Length; i++)
        {
            IUIAutomationElement el = arr.GetElement(i);
            if (!el.CurrentIsPassword)
            {
                return el;
            }
        }

        return null;
    }

    private static IUIAutomationElement? FindScrollablePane(IUIAutomation2 uia, IUIAutomationElement root)
    {
        IUIAutomationElement? named = FindByControlTypeAndName(uia, root, UIA_CONTROLTYPE_ID.UIA_PaneControlTypeId, "滚动面板");
        if (named is not null)
        {
            return named;
        }

        IUIAutomationCondition scrollCond = uia.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_IsScrollPatternAvailablePropertyId, true);
        IUIAutomationElementArray arr = root.FindAll(TreeScope.TreeScope_Descendants, scrollCond);
        for (int i = 0; i < arr.Length; i++)
        {
            IUIAutomationElement el = arr.GetElement(i);
            UIA_CONTROLTYPE_ID ct = el.CurrentControlType;
            if (ct is UIA_CONTROLTYPE_ID.UIA_PaneControlTypeId or UIA_CONTROLTYPE_ID.UIA_CustomControlTypeId or UIA_CONTROLTYPE_ID.UIA_ListControlTypeId)
            {
                if (ct == UIA_CONTROLTYPE_ID.UIA_PaneControlTypeId)
                {
                    return el;
                }
            }
        }

        return null;
    }

    private static string? FindCountLabel(IUIAutomation2 uia, IUIAutomationElement root)
    {
        IUIAutomationCondition cond = uia.CreatePropertyCondition(
            UIA_PROPERTY_ID.UIA_ControlTypePropertyId,
            (int)UIA_CONTROLTYPE_ID.UIA_TextControlTypeId);
        IUIAutomationElementArray arr = root.FindAll(TreeScope.TreeScope_Descendants, cond);
        for (int i = 0; i < arr.Length; i++)
        {
            string name = ReadAndFreeBstr(arr.GetElement(i).CurrentName);
            if (name.StartsWith("count:", StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    private static string ReadAndFreeBstr(BSTR bstr)
    {
        if (bstr.Value == null)
        {
            return string.Empty;
        }

        try
        {
            return bstr.ToString();
        }
        finally
        {
            PInvoke.SysFreeString(bstr);
        }
    }

    public static int RunHangWorker(string[] args)
    {
        long hwnd = 0;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--hwnd" && long.TryParse(args[i + 1], out long parsed))
            {
                hwnd = parsed;
            }
        }

        if (hwnd == 0)
        {
            Console.Error.WriteLine("Missing --hwnd");
            return 2;
        }

        using var client = new UiaProbeClient();
        UiaTreeProbeOutcome res = client.InspectTree(hwnd);
        Console.WriteLine($"hang-worker result: success={res.Success}, count={res.NodeCount}, ms={res.DurationMs:F1}, err={res.Error}");
        return res.Success ? 0 : 1;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();
        if (_thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        _queue.Dispose();
        _ready.Dispose();
    }
}
