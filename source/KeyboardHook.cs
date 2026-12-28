using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Lumi
{
    // Low-level keyboard + mouse-wheel hook that reliably handles:
    // 1) Fallback for any Windows-reserved shortcut (Start / Stop / Capture when RegisterHotKey fails with 1409).
    // 2) Proactive Capture shortcut interception (prevents Win+X quick-link menu or Start menu interference).
    // 3) Hold-to-peek original text shortcut (hides overlay while held without re-running OCR).
    // 4) Non-blocking scroll detection (mouse wheel & scroll keys) for instant overlay repositioning.
    internal sealed class KeyboardHook : IDisposable
    {
        private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MBUTTONUP = 0x0208;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WM_MOUSEHWHEEL = 0x020E;
        private const uint LLKHF_INJECTED = 0x10;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, HookCallback callback, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);

        private sealed class TriggerBinding
        {
            internal bool Active;
            internal ModifierCombo Modifiers;
            internal int Vk;
            internal int HotkeyId;
            internal bool RequireTranslationEnabled;
            internal bool Consumed;
        }

        private readonly IntPtr window;
        private readonly int hotkeyMessage;
        private readonly int peekMessage;
        private readonly int scrollMessage;
        private readonly Func<bool> translationEnabled;
        private readonly HookCallback keyboardCallback;
        private readonly HookCallback mouseCallback;

        private readonly TriggerBinding startBinding = new TriggerBinding();
        private readonly TriggerBinding stopBinding = new TriggerBinding();
        private readonly TriggerBinding captureBinding = new TriggerBinding();

        private bool handlePeek;
        private ModifierCombo peekModifiers;
        private int peekVk;
        private bool peeking;
        private bool peekSwallowed;
        private bool watchScroll;
        // v6.0.4 0 에서 시작하면 컴퓨터를 25~50일 켜 둔 때(TickCount 가 음수)에 늘 '방금'으로 잘못 본다
        private int lastScrollPostTick = unchecked(Environment.TickCount - 1000);

        // v6.0.4 영역을 옮기는 중의 Enter·Esc 는 루미가 삼킨다. 그 글쇠를 뗄 때까지 되풀이 입력도 함께 막는다.
        private readonly Func<bool> regionMoving;
        private int movingKey;

        // v6.0.4 글을 치는 중인지 알려고 '언제 쳤는지'만 적어 둔다. 어떤 글쇠를 눌렀는지는 남기지 않는다.
        internal const int TypingGapMs = 2000;
        private int heldKey;         // 누르고 있는 글쇠(0 = 없음)
        private int lastCharTick;
        private int lastTypedTick;
        internal int LastTypedTick { get { return lastTypedTick; } } // 0 = 치고 있지 않음

        private IntPtr hook;
        private IntPtr mouseHook;

        internal KeyboardHook(IntPtr window, int hotkeyMessage, int startId, int stopId, int captureId,
            int peekMessage, int scrollMessage, Func<bool> translationEnabled, Func<bool> regionMoving)
        {
            this.window = window;
            this.hotkeyMessage = hotkeyMessage;
            this.peekMessage = peekMessage;
            this.scrollMessage = scrollMessage;
            this.translationEnabled = translationEnabled;
            this.regionMoving = regionMoving;
            startBinding.HotkeyId = startId;
            startBinding.RequireTranslationEnabled = false;
            stopBinding.HotkeyId = stopId;
            stopBinding.RequireTranslationEnabled = true;
            captureBinding.HotkeyId = captureId;
            captureBinding.RequireTranslationEnabled = false;
            keyboardCallback = OnKey;
            mouseCallback = OnMouse;
        }

        internal bool IsInstalled { get { return hook != IntPtr.Zero; } }
        internal bool IsMouseHookInstalled { get { return mouseHook != IntPtr.Zero; } }

        // Dynamically arms or unhooks WH_MOUSE_LL so zero system mouse messages are marshaled while translation is OFF.
        internal void SyncMouseHook()
        {
            bool shouldRun = watchScroll && hook != IntPtr.Zero && translationEnabled();
            if (shouldRun)
            {
                if (mouseHook == IntPtr.Zero)
                    mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseCallback, GetModuleHandle(null), 0);
            }
            else if (mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(mouseHook);
                mouseHook = IntPtr.Zero;
            }
        }

        internal bool Configure(
            bool useStartHook, ModifierCombo startMod, Keys startKey,
            bool useStopHook, ModifierCombo stopMod, Keys stopKey,
            bool useCaptureHook, ModifierCombo captureMod, Keys captureKey,
            ModifierCombo peekMod, Keys peekKey,
            bool enableScrollWatch = true)
        {
            Uninstall();

            startBinding.Active = useStartHook && startKey != Keys.None;
            startBinding.Modifiers = startMod;
            startBinding.Vk = (int)startKey;
            startBinding.Consumed = false;

            stopBinding.Active = useStopHook && stopKey != Keys.None;
            stopBinding.Modifiers = stopMod;
            stopBinding.Vk = (int)stopKey;
            stopBinding.Consumed = false;

            captureBinding.Active = useCaptureHook && captureKey != Keys.None;
            captureBinding.Modifiers = captureMod;
            captureBinding.Vk = (int)captureKey;
            captureBinding.Consumed = false;

            handlePeek = peekKey != Keys.None;
            peekModifiers = peekMod;
            peekVk = (int)peekKey;
            watchScroll = enableScrollWatch && scrollMessage != 0;

            peekSwallowed = false;
            movingKey = 0;
            if (peeking)
            {
                peeking = false;
                PostMessage(window, peekMessage, IntPtr.Zero, IntPtr.Zero);
            }

            bool needKeyHook = startBinding.Active || stopBinding.Active || captureBinding.Active || handlePeek || watchScroll;
            if (!needKeyHook) return true;

            IntPtr module = GetModuleHandle(null);
            hook = SetWindowsHookEx(WH_KEYBOARD_LL, keyboardCallback, module, 0);
            SyncMouseHook();
            return hook != IntPtr.Zero;
        }

        private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            if (code == 0 && watchScroll)
            {
                int kind = message.ToInt32();
                if (kind == WM_MOUSEWHEEL || kind == WM_MOUSEHWHEEL ||
                    kind == WM_LBUTTONUP || kind == WM_RBUTTONUP || kind == WM_MBUTTONUP)
                    NotifyScroll(kind);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0)
            {
                KbdLlHookStruct info = (KbdLlHookStruct)Marshal.PtrToStructure(data, typeof(KbdLlHookStruct));
                if ((info.flags & LLKHF_INJECTED) == 0)
                {
                    int vk = (int)info.vkCode;
                    int kind = message.ToInt32();
                    bool isDown = kind == WM_KEYDOWN || kind == WM_SYSKEYDOWN;
                    bool isUp = kind == WM_KEYUP || kind == WM_SYSKEYUP;

                    if (HandleBinding(captureBinding, vk, isDown, isUp)) return new IntPtr(1);
                    if (HandleBinding(stopBinding, vk, isDown, isUp)) return new IntPtr(1);
                    if (HandleBinding(startBinding, vk, isDown, isUp)) return new IntPtr(1);

                    if (handlePeek)
                    {
                        if (vk == peekVk)
                        {
                            if (isDown)
                            {
                                if (peeking || peekSwallowed) return new IntPtr(1);
                                if (ModifiersMatch(peekModifiers))
                                {
                                    if (translationEnabled())
                                    {
                                        peeking = true;
                                        PostMessage(window, peekMessage, new IntPtr(1), IntPtr.Zero);
                                    }
                                    else
                                    {
                                        // 번역이 꺼져 있어도 루미 단축키(기본 Ctrl+Win+X)는 삼켜서 윈도우 Win+X 메뉴가 뜨지 않게 한다.
                                        peekSwallowed = true;
                                    }
                                    return new IntPtr(1);
                                }
                            }
                            else if (isUp && peeking)
                            {
                                peeking = false;
                                PostMessage(window, peekMessage, IntPtr.Zero, IntPtr.Zero);
                                return new IntPtr(1);
                            }
                            else if (isUp && peekSwallowed)
                            {
                                peekSwallowed = false;
                                return new IntPtr(1);
                            }
                        }
                        else if (isUp && peeking && IsModifierKey(vk))
                        {
                            peeking = false;
                            // v6.0.4 조합키를 먼저 떼도 글자 글쇠는 아직 눌려 있다. 뗄 때까지 삼켜서 앞 프로그램에 글자가 들어가지 않게 한다.
                            peekSwallowed = true;
                            PostMessage(window, peekMessage, IntPtr.Zero, IntPtr.Zero);
                        }
                    }

                    if (HandleMovingKey(vk, isDown, isUp)) return new IntPtr(1);
                    // 누르고 있는 글쇠의 되풀이는 글을 치는 것이 아니다(게임에서 걷기). 지우기는 누르고 있는 동안 계속 지워지므로 센다
                    if (isDown && (vk != heldKey || vk == 0x08 || vk == 0x2E)) NoteTyping(vk);
                    if (isDown) heldKey = vk;
                    else if (isUp && vk == heldKey) heldKey = 0;
                    if (isDown && watchScroll && IsScrollKey(vk))
                        NotifyScroll(vk);
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        // 영역을 옮기는 중의 Enter(확정)·Esc(취소). 전에는 앞 프로그램에도 함께 들어가 글이 보내지거나 창이 닫혔다.
        private bool HandleMovingKey(int vk, bool isDown, bool isUp)
        {
            if (vk != 0x0D && vk != 0x1B) return false;
            if (movingKey == vk)
            {
                if (isUp) movingKey = 0;
                return true;
            }
            if (!isDown || scrollMessage == 0 || regionMoving == null || !regionMoving()) return false;
            if (Down(0x11) || Down(0x12) || Down(0x5B) || Down(0x5C)) return false; // Ctrl+Esc·Alt+Enter 같은 조합은 그대로 둔다
            if (!PostMessage(window, scrollMessage, new IntPtr(vk), IntPtr.Zero)) return false;
            movingKey = vk;
            return true;
        }

        private void NoteTyping(int vk)
        {
            if (!translationEnabled())
            {
                lastCharTick = 0;
                lastTypedTick = 0;
                return;
            }
            bool command = Down(0x11) || Down(0x12) || Down(0x5B) || Down(0x5C);
            NoteTyping(vk, command, Down(0x11), Environment.TickCount);
        }

        // command = Ctrl·Alt·Win 을 누른 채 (글자가 들어가지 않는 단축키). 붙여넣기(Ctrl+V)만 글을 친 것으로 본다.
        internal void NoteTyping(int vk, bool command, bool ctrl, int now)
        {
            if (vk == 0x0D)
            {
                // Enter = 다 쳤다. 이제 바뀌는 글은 바로 번역한다
                lastCharTick = 0;
                lastTypedTick = 0;
                return;
            }
            int stamp = now == 0 ? 1 : now; // 0 은 '없음' 표시로 쓴다
            if (command)
            {
                if (ctrl && vk == 0x56) lastTypedTick = stamp;
                return;
            }
            if (!IsCharacterKey(vk)) return;
            // 글쇠 하나만 누르는 단축키(다음 글 보기 같은)는 글을 치는 것이 아니므로, 이어서 누를 때부터 센다
            if (lastCharTick != 0 && unchecked((uint)(now - lastCharTick)) <= TypingGapMs) lastTypedTick = stamp;
            lastCharTick = stamp;
        }

        private static bool IsCharacterKey(int vk)
        {
            return vk >= 0x30 && vk <= 0x39 ||          // 0-9
                vk >= 0x41 && vk <= 0x5A ||             // A-Z
                vk >= 0x60 && vk <= 0x6F ||             // 숫자판
                vk >= 0xBA && vk <= 0xC0 ||             // ; = , - . / `
                vk >= 0xDB && vk <= 0xDF || vk == 0xE2 || // [ \ ] '
                vk == 0x20 || vk == 0x08 || vk == 0x2E;  // Space, Backspace, Delete
        }

        private void NotifyScroll(int kind)
        {
            if (scrollMessage == 0 || !translationEnabled()) return;
            int now = Environment.TickCount;
            if (unchecked((uint)(now - lastScrollPostTick)) >= 35)
            {
                lastScrollPostTick = now;
                PostMessage(window, scrollMessage, new IntPtr(kind), IntPtr.Zero);
            }
        }

        private static bool IsScrollKey(int vk)
        {
            return vk == 0x21 || vk == 0x22 || // PageUp, PageDown
                vk == 0x23 || vk == 0x24 ||    // End, Home
                vk == 0x25 || vk == 0x26 ||    // Left, Up
                vk == 0x27 || vk == 0x28 ||    // Right, Down
                vk == 0x0D || vk == 0x20 ||    // Enter, Space
                vk == 0x09 || vk == 0x08 ||    // Tab, Backspace
                vk == 0x1B || vk == 0x2E;      // Escape, Delete
        }

        private bool HandleBinding(TriggerBinding binding, int vk, bool isDown, bool isUp)
        {
            if (!binding.Active || vk != binding.Vk) return false;
            if (isUp)
            {
                if (binding.Consumed) { binding.Consumed = false; return true; }
                return false;
            }
            if (isDown)
            {
                if (binding.Consumed) return true;
                if ((!binding.RequireTranslationEnabled || translationEnabled()) && ModifiersMatch(binding.Modifiers))
                {
                    if (PostMessage(window, hotkeyMessage, new IntPtr(binding.HotkeyId), IntPtr.Zero))
                    {
                        binding.Consumed = true;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsModifierKey(int vk)
        {
            return vk == 0x10 || vk == 0xA0 || vk == 0xA1 || // Shift
                vk == 0x11 || vk == 0xA2 || vk == 0xA3 ||    // Ctrl
                vk == 0x12 || vk == 0xA4 || vk == 0xA5 ||    // Alt
                vk == 0x5B || vk == 0x5C;                    // Win
        }

        internal static bool MatchModifierState(ModifierCombo combo, bool ctrl, bool shift, bool alt, bool win)
        {
            switch (combo)
            {
                case ModifierCombo.CtrlShift: return ctrl && shift && !alt && !win;
                case ModifierCombo.CtrlAlt: return ctrl && alt && !shift && !win;
                case ModifierCombo.AltShift: return alt && shift && !ctrl && !win;
                default: return ctrl && win && !shift && !alt;
            }
        }

        private static bool ModifiersMatch(ModifierCombo combo)
        {
            bool ctrl = Down(0x11) || Down(0xA2) || Down(0xA3);
            bool shift = Down(0x10) || Down(0xA0) || Down(0xA1);
            bool alt = Down(0x12) || Down(0xA4) || Down(0xA5);
            bool win = Down(0x5B) || Down(0x5C);
            return MatchModifierState(combo, ctrl, shift, alt, win);
        }

        private static bool Down(int key) { return GetAsyncKeyState(key) < 0; }

        private void Uninstall()
        {
            if (hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }
            if (mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(mouseHook);
                mouseHook = IntPtr.Zero;
            }
        }

        public void Dispose() { Uninstall(); }
    }
}
