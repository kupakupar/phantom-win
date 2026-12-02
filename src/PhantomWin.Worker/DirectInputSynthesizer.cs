using System.Runtime.InteropServices;
using PhantomWin.Contracts.Geometry;
using static PhantomWin.Worker.DirectInputNative;

namespace PhantomWin.Worker;

internal enum MouseButtonKind
{
    Left,
    Right,
    Middle
}

/// <summary>
/// SendInput 鼠标/滚轮/拖拽/Unicode 文本/组合键合成与按键表达式解析器。
/// </summary>
internal static class DirectInputSynthesizer
{
    internal static void TapAltUnlock()
    {
        Input[] inputs =
        [
            MakeKeyInput(VkMenu, 0, KeyEventfExtendedKey),
            MakeKeyInput(VkMenu, 0, KeyEventfExtendedKey | KeyEventfKeyUp)
        ];
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    internal static void SendMouseMove(ScreenPx screenPt)
    {
        (int normX, int normY) = ToVirtualDesktopNormalized(screenPt);
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;
        Input[] move = [MakeMouseInput(normX, normY, moveFlags)];
        _ = SendInput(1, move, Marshal.SizeOf<Input>());
    }

    internal static void SendMouseClick(ScreenPx screenPt, MouseButtonKind button, bool doubleClick)
    {
        (int normX, int normY) = ToVirtualDesktopNormalized(screenPt);
        (uint downFlag, uint upFlag) = button switch
        {
            MouseButtonKind.Right => (MouseEventfRightDown, MouseEventfRightUp),
            MouseButtonKind.Middle => (MouseEventfMiddleDown, MouseEventfMiddleUp),
            _ => (MouseEventfLeftDown, MouseEventfLeftUp)
        };
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;

        Input[] moveAndDown =
        [
            MakeMouseInput(normX, normY, moveFlags),
            MakeMouseInput(normX, normY, moveFlags | downFlag)
        ];
        _ = SendInput((uint)moveAndDown.Length, moveAndDown, Marshal.SizeOf<Input>());
        Thread.Sleep(15);

        Input[] up = [MakeMouseInput(normX, normY, moveFlags | upFlag)];
        _ = SendInput(1, up, Marshal.SizeOf<Input>());

        if (doubleClick)
        {
            Thread.Sleep(30);
            Input[] second =
            [
                MakeMouseInput(normX, normY, moveFlags | downFlag),
                MakeMouseInput(normX, normY, moveFlags | upFlag)
            ];
            _ = SendInput((uint)second.Length, second, Marshal.SizeOf<Input>());
        }
    }

    internal static void SendMouseWheel(int wheelDeltaY, int wheelDeltaX)
    {
        SendWheelAxis(wheelDeltaY, MouseEventfWheel);
        SendWheelAxis(wheelDeltaX, MouseEventfHWheel);
    }

    private static void SendWheelAxis(int delta, uint eventFlag)
    {
        int clamped = Math.Clamp(delta, -50, 50);
        if (clamped == 0)
        {
            return;
        }

        int remaining = Math.Abs(clamped);
        int sign = Math.Sign(clamped);
        while (remaining > 0)
        {
            int chunk = Math.Min(3, remaining);
            Input[] wheel = [MakeMouseInput(0, 0, eventFlag, unchecked((uint)(sign * chunk * WheelDeltaUnit)))];
            _ = SendInput(1, wheel, Marshal.SizeOf<Input>());
            remaining -= chunk;
            if (remaining > 0)
            {
                Thread.Sleep(10);
            }
        }
    }

    internal static void SendMouseDrag(ScreenPx startPt, ScreenPx endPt, int dragSteps, int dragDurationMs)
    {
        int steps = Math.Clamp(dragSteps > 0 ? dragSteps : 10, 2, 60);
        int totalMs = Math.Clamp(dragDurationMs >= 0 ? dragDurationMs : 120, 0, 2000);
        int perStepMs = totalMs > 0 ? Math.Max(1, totalMs / steps) : 0;
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;

        (int sx, int sy) = ToVirtualDesktopNormalized(startPt);
        Input[] startSeq =
        [
            MakeMouseInput(sx, sy, moveFlags),
            MakeMouseInput(sx, sy, moveFlags | MouseEventfLeftDown)
        ];
        _ = SendInput((uint)startSeq.Length, startSeq, Marshal.SizeOf<Input>());
        Thread.Sleep(25);

        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            int px = (int)Math.Round(startPt.X + ((endPt.X - startPt.X) * t));
            int py = (int)Math.Round(startPt.Y + ((endPt.Y - startPt.Y) * t));
            (int nx, int ny) = ToVirtualDesktopNormalized(new ScreenPx(px, py));
            Input[] stepMove = [MakeMouseInput(nx, ny, moveFlags)];
            _ = SendInput(1, stepMove, Marshal.SizeOf<Input>());
            if (perStepMs > 0 && i < steps)
            {
                Thread.Sleep(perStepMs);
            }
        }

        Thread.Sleep(25);
        (int ex, int ey) = ToVirtualDesktopNormalized(endPt);
        Input[] upSeq = [MakeMouseInput(ex, ey, moveFlags | MouseEventfLeftUp)];
        _ = SendInput(1, upSeq, Marshal.SizeOf<Input>());
    }

    internal static void SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        const int maxChunkChars = 64;
        var buffer = new List<Input>(maxChunkChars * 2);

        void Flush()
        {
            if (buffer.Count == 0)
            {
                return;
            }

            Input[] arr = buffer.ToArray();
            _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<Input>());
            buffer.Clear();
        }

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                Flush();
                SendKeyCombo([], VkReturn);
                Thread.Sleep(15);
                continue;
            }

            if (ch == '\n')
            {
                Flush();
                SendKeyCombo([], VkReturn);
                Thread.Sleep(15);
                continue;
            }

            if (ch == '\t')
            {
                Flush();
                SendKeyCombo([], VkTab);
                Thread.Sleep(15);
                continue;
            }

            buffer.Add(MakeKeyInput(0, ch, KeyEventfUnicode));
            buffer.Add(MakeKeyInput(0, ch, KeyEventfUnicode | KeyEventfKeyUp));

            if (buffer.Count >= maxChunkChars * 2)
            {
                Flush();
                Thread.Sleep(8);
            }
        }

        Flush();
    }

    internal static void SendKeyCombo(IReadOnlyList<ushort> modifiers, ushort mainVk)
    {
        var list = new List<Input>((modifiers.Count * 2) + 2);
        foreach (ushort mod in modifiers)
        {
            list.Add(MakeKeyInput(mod, 0, IsExtendedVirtualKey(mod) ? KeyEventfExtendedKey : 0u));
        }

        uint mainFlags = IsExtendedVirtualKey(mainVk) ? KeyEventfExtendedKey : 0u;
        list.Add(MakeKeyInput(mainVk, 0, mainFlags));
        list.Add(MakeKeyInput(mainVk, 0, mainFlags | KeyEventfKeyUp));

        for (int i = modifiers.Count - 1; i >= 0; i--)
        {
            ushort mod = modifiers[i];
            list.Add(MakeKeyInput(mod, 0, (IsExtendedVirtualKey(mod) ? KeyEventfExtendedKey : 0u) | KeyEventfKeyUp));
        }

        Input[] arr = list.ToArray();
        _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<Input>());
    }

    internal static bool TryParseKeyCombo(string? raw, out List<ushort> modifiers, out ushort mainVk, out string? error)
    {
        modifiers = [];
        mainVk = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "PressKey 需要提供按键名称或组合键（例如 Enter、Tab、Ctrl+S、Escape）。";
            return false;
        }

        string[] parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = $"无效的按键表达式 '{raw}'。";
            return false;
        }

        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i];
            bool isLast = i == parts.Length - 1;

            if (!isLast && TryMapModifier(token, out ushort modVk))
            {
                if (!modifiers.Contains(modVk))
                {
                    modifiers.Add(modVk);
                }

                continue;
            }

            if (!isLast)
            {
                error = $"按键组合 '{raw}' 中的修饰键 '{token}' 无效（支持 Ctrl / Shift / Alt / Win）。";
                return false;
            }

            if (!TryMapVirtualKey(token, out mainVk))
            {
                error = $"不支持的主按键名称 '{token}'。";
                return false;
            }
        }

        return mainVk != 0;
    }

    private static (int NormX, int NormY) ToVirtualDesktopNormalized(ScreenPx screenPt)
    {
        int vx = GetSystemMetrics(SmXVirtualScreen);
        int vy = GetSystemMetrics(SmYVirtualScreen);
        int vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        int vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        int normX = (int)Math.Round(((screenPt.X - vx) * 65535.0) / Math.Max(1, vw - 1));
        int normY = (int)Math.Round(((screenPt.Y - vy) * 65535.0) / Math.Max(1, vh - 1));
        return (Math.Clamp(normX, 0, 65535), Math.Clamp(normY, 0, 65535));
    }

    private static bool TryMapModifier(string token, out ushort vk)
    {
        switch (token.ToLowerInvariant())
        {
            case "ctrl":
            case "control":
                vk = VkControl;
                return true;
            case "shift":
                vk = VkShift;
                return true;
            case "alt":
            case "menu":
                vk = VkMenu;
                return true;
            case "win":
            case "meta":
            case "super":
                vk = VkLWin;
                return true;
            default:
                vk = 0;
                return false;
        }
    }

    private static bool TryMapVirtualKey(string token, out ushort vk)
    {
        string lower = token.ToLowerInvariant();
        switch (lower)
        {
            case "enter":
            case "return":
                vk = VkReturn;
                return true;
            case "tab":
                vk = VkTab;
                return true;
            case "esc":
            case "escape":
                vk = VkEscape;
                return true;
            case "space":
                vk = VkSpace;
                return true;
            case "backspace":
            case "back":
                vk = VkBack;
                return true;
            case "delete":
            case "del":
                vk = VkDelete;
                return true;
            case "insert":
            case "ins":
                vk = VkInsert;
                return true;
            case "home":
                vk = VkHome;
                return true;
            case "end":
                vk = VkEnd;
                return true;
            case "pageup":
            case "pgup":
                vk = VkPrior;
                return true;
            case "pagedown":
            case "pgdn":
                vk = VkNext;
                return true;
            case "up":
                vk = VkUp;
                return true;
            case "down":
                vk = VkDown;
                return true;
            case "left":
                vk = VkLeft;
                return true;
            case "right":
                vk = VkRight;
                return true;
            case "ctrl":
            case "control":
                vk = VkControl;
                return true;
            case "shift":
                vk = VkShift;
                return true;
            case "alt":
            case "menu":
                vk = VkMenu;
                return true;
            case "win":
                vk = VkLWin;
                return true;
        }

        if (lower.Length is 2 or 3 && lower[0] == 'f' &&
            int.TryParse(lower.AsSpan(1), out int fNum) && fNum is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + (fNum - 1));
            return true;
        }

        if (token.Length == 1)
        {
            char upper = char.ToUpperInvariant(token[0]);
            if (upper is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = upper;
                return true;
            }
        }

        vk = 0;
        return false;
    }

    private static bool IsExtendedVirtualKey(ushort vk) =>
        vk is VkInsert or VkDelete or VkHome or VkEnd or VkPrior or VkNext or VkLeft or VkUp or VkRight or VkDown or VkLWin;

    private static Input MakeMouseInput(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        Type = InputMouse,
        Data = new InputUnion
        {
            Mouse = new MouseInput
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                Flags = flags,
                Time = 0,
                ExtraInfo = 0
            }
        }
    };

    private static Input MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                Vk = vk,
                Scan = scan,
                Flags = flags,
                Time = 0,
                ExtraInfo = 0
            }
        }
    };
}
