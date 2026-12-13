#if VISUALEQ_MAC
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OpenTK;
using OpenTK.Input;

namespace VisualEQ.Engine
{
    // macOS replacement for OpenTK's GameWindow and KeyboardKeyEventArgs. OpenTK 1.x's own macOS
    // window code crashes on .NET Core and has no Apple silicon support, so on the Mac the window,
    // input and OpenGL context come from GLFW. Everything drawn still goes through OpenTK's GL class.
    //
    // Being in the VisualEQ.Engine namespace, these two classes take precedence over OpenTK's, so
    // EngineCore needs no changes to use them. Only the members EngineCore uses exist. Windows and
    // Linux builds don't compile this file (VISUALEQ_MAC comes from Directory.Build.props).
    //
    // Sizes and mouse positions are in macOS points, like Windows' window coordinates. Only
    // FramebufferWidth/Height are in real pixels (twice as many on a Retina display).
    public class KeyboardKeyEventArgs : EventArgs
    {
        public Key Key { get; internal set; }
        public bool Control { get; internal set; }
        public bool Shift { get; internal set; }
        public bool Alt { get; internal set; }
    }

    public class GameWindow
    {
        const int BackgroundFps = 30; // while another app has the keyboard focus

        IntPtr _window;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        double _lastFrame, _refreshRate = 60;
        bool _running, _focused = true, _inFrame, _cursorVisible = true;
        string _title;
        int _mouseX, _mouseY;
        double _wheelRest;

        // GLFW keeps only the raw function pointers, so the delegates must stay referenced here.
        readonly List<Delegate> _callbacks = new List<Delegate>();
        // Which Key was reported for a physical key, so its release reports the same one.
        readonly Dictionary<int, Key> _heldKeys = new Dictionary<int, Key>();

        public int Width { get; private set; }
        public int Height { get; private set; }
        public int FramebufferWidth { get; private set; }
        public int FramebufferHeight { get; private set; }
        public Icon Icon { get; set; } // the Mac takes the icon from the .app bundle

        // Keeps counting while the cursor is hidden for mouse-look, even past the screen edges.
        protected (double X, double Y) RawMousePosition { get; private set; }

        public event EventHandler<MouseMoveEventArgs> MouseMove;
        public event EventHandler<MouseButtonEventArgs> MouseDown;
        public event EventHandler<MouseButtonEventArgs> MouseUp;
        public event EventHandler<MouseWheelEventArgs> MouseWheel;
        public event EventHandler<KeyPressEventArgs> KeyPress;
        public event EventHandler<EventArgs> Resize;
        public event EventHandler<FrameEventArgs> UpdateFrame;

        public string Title
        {
            get => _title;
            set { _title = value; Glfw.SetWindowTitle(_window, Glfw.Utf8(value)); }
        }

        // Hiding also locks the cursor in place; showing puts it back where it was.
        public bool CursorVisible
        {
            get => _cursorVisible;
            set
            {
                if (_cursorVisible == value) return;
                _cursorVisible = value;
                Glfw.SetInputMode(_window, Glfw.CURSOR, value ? Glfw.CURSOR_NORMAL : Glfw.CURSOR_DISABLED);
            }
        }

        public GameWindow(int width, int height, string title)
        {
            Keep<Glfw.ErrorFn>((code, text) =>
                Console.WriteLine($"[GLFW] {code}: {Marshal.PtrToStringUTF8(text)}"), f => Glfw.SetErrorCallback(f));
            // GLFW would otherwise change the working folder to the .app's Resources.
            Glfw.InitHint(Glfw.COCOA_CHDIR_RESOURCES, 0);
            if (Glfw.Init() == 0) throw new Exception("GLFW could not start");

            Glfw.WindowHint(Glfw.CONTEXT_VERSION_MAJOR, 4);
            Glfw.WindowHint(Glfw.CONTEXT_VERSION_MINOR, 1);
            Glfw.WindowHint(Glfw.OPENGL_FORWARD_COMPAT, 1);
            Glfw.WindowHint(Glfw.OPENGL_PROFILE, Glfw.OPENGL_CORE_PROFILE);
            Glfw.WindowHint(Glfw.MAXIMIZED, 1);
            Glfw.WindowHint(Glfw.DEPTH_BITS, 24);
            Glfw.WindowHint(Glfw.STENCIL_BITS, 0);
            _window = Glfw.CreateWindow(width, height, Glfw.Utf8(title), IntPtr.Zero, IntPtr.Zero);
            if (_window == IntPtr.Zero) throw new Exception("Could not open an OpenGL 4.1 window");
            _title = title;

            Glfw.MakeContextCurrent(_window);
            Glfw.SwapInterval(1); // display refresh rate, no tearing
            LoadGlFunctions();

            var mode = Glfw.GetVideoMode(Glfw.GetPrimaryMonitor());
            if (mode != IntPtr.Zero) _refreshRate = Math.Max(30, Marshal.ReadInt32(mode, 5 * sizeof(int)));

            ReadSizes();
            Subscribe();
        }

        // Fills in the function table of OpenTK's GL class. OpenTK only does that through its
        // GraphicsContext, which starts the macOS platform code that crashes, hence the reflection.
        static void LoadGlFunctions()
        {
            const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var gl = typeof(OpenTK.Graphics.OpenGL4.GL);
            object Field(string name) =>
                (gl.GetField(name, all) ?? throw new Exception($"OpenTK changed: GL.{name} is missing")).GetValue(null);
            RuntimeHelpers.RunClassConstructor(gl.TypeHandle);
            var names = (byte[])Field("EntryPointNames"); // "glFoo\0glBar\0..."
            var offsets = (int[])Field("EntryPointNameOffsets");
            var functions = (IntPtr[])Field("EntryPoints");
            for (var i = 0; i < functions.Length; i++)
            {
                var end = Array.IndexOf(names, (byte)0, offsets[i]);
                functions[i] = Glfw.GetProcAddress(Encoding.ASCII.GetString(names, offsets[i], end - offsets[i]));
            }
        }

        void Keep<T>(T callback, Action<T> register) where T : Delegate
        {
            _callbacks.Add(callback);
            register(callback);
        }

        void ReadSizes()
        {
            Glfw.GetWindowSize(_window, out var w, out var h);
            Glfw.GetFramebufferSize(_window, out var fw, out var fh);
            if (w <= 0 || h <= 0 || fw <= 0 || fh <= 0) return; // minimized
            (Width, Height, FramebufferWidth, FramebufferHeight) = (w, h, fw, fh);
        }

        void Subscribe()
        {
            // Both fire for a resize; only the second when the window moves to a display with
            // another pixel density.
            Keep<Glfw.SizeFn>((_, w, h) => SizeChanged(), f => Glfw.SetWindowSizeCallback(_window, f));
            Keep<Glfw.SizeFn>((_, w, h) => SizeChanged(), f => Glfw.SetFramebufferSizeCallback(_window, f));
            // macOS holds the main loop while a window edge is dragged, and asks for redraws here.
            Keep<Glfw.WindowFn>(_ => { if (_running) Frame(); }, f => Glfw.SetWindowRefreshCallback(_window, f));
            Keep<Glfw.FocusFn>((_, focused) =>
            {
                _focused = focused != 0;
                if (!_focused) ReleaseKeys();
            }, f => Glfw.SetWindowFocusCallback(_window, f));

            Keep<Glfw.CursorFn>((_, x, y) =>
            {
                RawMousePosition = (x, y);
                var (dx, dy) = ((int)x - _mouseX, (int)y - _mouseY);
                (_mouseX, _mouseY) = ((int)x, (int)y);
                MouseMove?.Invoke(this, new MouseMoveEventArgs(_mouseX, _mouseY, dx, dy));
            }, f => Glfw.SetCursorPosCallback(_window, f));

            Keep<Glfw.ButtonFn>((_, button, action, mods) =>
            {
                if (button > 2) return;
                var which = button == 0 ? MouseButton.Left : button == 1 ? MouseButton.Right : MouseButton.Middle;
                var down = action == Glfw.PRESS;
                var args = new MouseButtonEventArgs(_mouseX, _mouseY, which, down);
                if (down) MouseDown?.Invoke(this, args);
                else MouseUp?.Invoke(this, args);
            }, f => Glfw.SetMouseButtonCallback(_window, f));

            Keep<Glfw.CursorFn>((_, x, y) =>
            {
                // A trackpad sends many small fractions. Delta is a whole number of notches, so
                // carry the remainder over instead of losing it.
                _wheelRest += y;
                var notches = (int)_wheelRest;
                if (notches == 0) return;
                _wheelRest -= notches;
                MouseWheel?.Invoke(this, new MouseWheelEventArgs(_mouseX, _mouseY, 0, notches));
            }, f => Glfw.SetScrollCallback(_window, f));

            Keep<Glfw.KeyFn>((_, key, scancode, action, mods) => KeyChanged(key, scancode, action, mods),
                f => Glfw.SetKeyCallback(_window, f));
            Keep<Glfw.CharFn>((_, codepoint) =>
            {
                // ImGui takes 16-bit characters. 0xF700+ are macOS's codes for arrow and function keys.
                if (codepoint < 0xD800) KeyPress?.Invoke(this, new KeyPressEventArgs((char)codepoint));
            }, f => Glfw.SetCharCallback(_window, f));
        }

        void SizeChanged()
        {
            ReadSizes();
            if (_running) Resize?.Invoke(this, EventArgs.Empty);
        }

        void KeyChanged(int glfwKey, int scancode, int action, int mods)
        {
            if (action == Glfw.RELEASE)
            {
                if (!_heldKeys.TryGetValue(scancode, out var held)) return;
                _heldKeys.Remove(scancode);
                OnKeyUp(KeyArgs(held, mods));
                return;
            }
            if (action == Glfw.REPEAT && !_heldKeys.ContainsKey(scancode)) return;

            if (!_heldKeys.TryGetValue(scancode, out var key))
            {
                // Keys are named by position (W/A/S/D stay together on AZERTY as Z/Q/S/D). Shortcuts
                // go by the letter printed on the key instead, so Cmd+A, Cmd+Z... are the usual ones.
                key = Glfw.ToKey(glfwKey);
                if ((mods & (Glfw.MOD_CONTROL | Glfw.MOD_SUPER)) != 0)
                {
                    var label = Marshal.PtrToStringUTF8(Glfw.GetKeyName(glfwKey, scancode));
                    if (label?.Length == 1 && label[0] >= 'a' && label[0] <= 'z') key = Key.A + (label[0] - 'a');
                }
                if (key == Key.Unknown) return;
                _heldKeys[scancode] = key;
            }
            OnKeyDown(KeyArgs(key, mods));
        }

        // Cmd counts as Ctrl: every shortcut works with either.
        static KeyboardKeyEventArgs KeyArgs(Key key, int mods) => new KeyboardKeyEventArgs
        {
            Key     = key,
            Control = (mods & (Glfw.MOD_CONTROL | Glfw.MOD_SUPER)) != 0,
            Shift   = (mods & Glfw.MOD_SHIFT) != 0,
            Alt     = (mods & Glfw.MOD_ALT) != 0
        };

        void ReleaseKeys()
        {
            var held = new List<Key>(_heldKeys.Values);
            _heldKeys.Clear();
            foreach (var key in held) OnKeyUp(KeyArgs(key, 0));
        }

        protected virtual void OnKeyDown(KeyboardKeyEventArgs e) { }
        protected virtual void OnKeyUp(KeyboardKeyEventArgs e) { }
        protected virtual void OnUpdateFrame(FrameEventArgs e) => UpdateFrame?.Invoke(this, e);
        protected virtual void OnRenderFrame(FrameEventArgs e) { }
        protected virtual void OnClosing(CancelEventArgs e) { }
        protected virtual void OnUnload(EventArgs e) { }

        public void Run()
        {
            _running = true;
            Resize?.Invoke(this, EventArgs.Empty);
            Glfw.FocusWindow(_window);
            _lastFrame = _clock.Elapsed.TotalSeconds;
            while (_running)
            {
                Glfw.PollEvents();
                if (Glfw.WindowShouldClose(_window) != 0)
                {
                    var closing = new CancelEventArgs();
                    OnClosing(closing);
                    if (!closing.Cancel) break;
                    Glfw.SetWindowShouldClose(_window, 0);
                }
                Frame();

                // Waiting for the display is normally what sets the pace, but macOS doesn't do that
                // for a window that is covered or minimized.
                var fps = _focused ? _refreshRate * 1.1 : BackgroundFps;
                var wait = 1 / fps - (_clock.Elapsed.TotalSeconds - _lastFrame);
                if (wait >= 0.001) Thread.Sleep((int)(wait * 1000));
            }
            _running = false;
            OnUnload(EventArgs.Empty);
        }

        void Frame()
        {
            if (_inFrame) return;
            _inFrame = true;
            try
            {
                var now = _clock.Elapsed.TotalSeconds;
                var elapsed = new FrameEventArgs(Math.Max(1e-5, now - _lastFrame));
                _lastFrame = now;
                OnUpdateFrame(elapsed);
                OnRenderFrame(elapsed);
            }
            finally { _inFrame = false; }
        }

        protected void SwapBuffers() => Glfw.SwapBuffers(_window);
        public void Exit() => _running = false;

        // The macOS clipboard, for copy and paste in text fields. ImGui calls these directly.
        public (IntPtr Get, IntPtr Set) ClipboardFunctions()
        {
            Glfw.GetClipboardFn get = _ => Glfw.GetClipboardString(_window);
            Glfw.SetClipboardFn set = (_, text) => Glfw.SetClipboardString(_window, text);
            _callbacks.Add(get);
            _callbacks.Add(set);
            return (Marshal.GetFunctionPointerForDelegate(get), Marshal.GetFunctionPointerForDelegate(set));
        }

        static class Glfw
        {
            public const int RELEASE = 0, PRESS = 1, REPEAT = 2;
            public const int MOD_SHIFT = 1, MOD_CONTROL = 2, MOD_ALT = 4, MOD_SUPER = 8;
            public const int MAXIMIZED = 0x20008, DEPTH_BITS = 0x21005, STENCIL_BITS = 0x21006;
            public const int CONTEXT_VERSION_MAJOR = 0x22002, CONTEXT_VERSION_MINOR = 0x22003;
            public const int OPENGL_FORWARD_COMPAT = 0x22006, OPENGL_PROFILE = 0x22008, OPENGL_CORE_PROFILE = 0x32001;
            public const int CURSOR = 0x33001, CURSOR_NORMAL = 0x34001, CURSOR_DISABLED = 0x34003;
            public const int COCOA_CHDIR_RESOURCES = 0x51001;

            public delegate void ErrorFn(int code, IntPtr text);
            public delegate void WindowFn(IntPtr window);
            public delegate void SizeFn(IntPtr window, int width, int height);
            public delegate void FocusFn(IntPtr window, int focused);
            public delegate void CursorFn(IntPtr window, double x, double y);
            public delegate void ButtonFn(IntPtr window, int button, int action, int mods);
            public delegate void KeyFn(IntPtr window, int key, int scancode, int action, int mods);
            public delegate void CharFn(IntPtr window, uint codepoint);
            public delegate IntPtr GetClipboardFn(IntPtr userData);
            public delegate void SetClipboardFn(IntPtr userData, IntPtr text);

            const string Lib = "libglfw.3"; // libglfw.3.dylib from the OpenTK.redist.glfw package

            [DllImport(Lib, EntryPoint = "glfwInit")] public static extern int Init();
            [DllImport(Lib, EntryPoint = "glfwInitHint")] public static extern void InitHint(int hint, int value);
            [DllImport(Lib, EntryPoint = "glfwWindowHint")] public static extern void WindowHint(int hint, int value);
            [DllImport(Lib, EntryPoint = "glfwCreateWindow")] public static extern IntPtr CreateWindow(int width, int height, byte[] title, IntPtr monitor, IntPtr share);
            [DllImport(Lib, EntryPoint = "glfwMakeContextCurrent")] public static extern void MakeContextCurrent(IntPtr window);
            [DllImport(Lib, EntryPoint = "glfwGetProcAddress")] public static extern IntPtr GetProcAddress([MarshalAs(UnmanagedType.LPStr)] string name);
            [DllImport(Lib, EntryPoint = "glfwSwapInterval")] public static extern void SwapInterval(int interval);
            [DllImport(Lib, EntryPoint = "glfwSwapBuffers")] public static extern void SwapBuffers(IntPtr window);
            [DllImport(Lib, EntryPoint = "glfwPollEvents")] public static extern void PollEvents();
            [DllImport(Lib, EntryPoint = "glfwFocusWindow")] public static extern void FocusWindow(IntPtr window);
            [DllImport(Lib, EntryPoint = "glfwWindowShouldClose")] public static extern int WindowShouldClose(IntPtr window);
            [DllImport(Lib, EntryPoint = "glfwSetWindowShouldClose")] public static extern void SetWindowShouldClose(IntPtr window, int value);
            [DllImport(Lib, EntryPoint = "glfwSetWindowTitle")] public static extern void SetWindowTitle(IntPtr window, byte[] title);
            [DllImport(Lib, EntryPoint = "glfwGetWindowSize")] public static extern void GetWindowSize(IntPtr window, out int width, out int height);
            [DllImport(Lib, EntryPoint = "glfwGetFramebufferSize")] public static extern void GetFramebufferSize(IntPtr window, out int width, out int height);
            [DllImport(Lib, EntryPoint = "glfwGetPrimaryMonitor")] public static extern IntPtr GetPrimaryMonitor();
            [DllImport(Lib, EntryPoint = "glfwGetVideoMode")] public static extern IntPtr GetVideoMode(IntPtr monitor);
            [DllImport(Lib, EntryPoint = "glfwSetInputMode")] public static extern void SetInputMode(IntPtr window, int mode, int value);
            [DllImport(Lib, EntryPoint = "glfwGetKeyName")] public static extern IntPtr GetKeyName(int key, int scancode);
            [DllImport(Lib, EntryPoint = "glfwGetClipboardString")] public static extern IntPtr GetClipboardString(IntPtr window);
            [DllImport(Lib, EntryPoint = "glfwSetClipboardString")] public static extern void SetClipboardString(IntPtr window, IntPtr text);
            [DllImport(Lib, EntryPoint = "glfwSetErrorCallback")] public static extern IntPtr SetErrorCallback(ErrorFn f);
            [DllImport(Lib, EntryPoint = "glfwSetWindowSizeCallback")] public static extern IntPtr SetWindowSizeCallback(IntPtr window, SizeFn f);
            [DllImport(Lib, EntryPoint = "glfwSetFramebufferSizeCallback")] public static extern IntPtr SetFramebufferSizeCallback(IntPtr window, SizeFn f);
            [DllImport(Lib, EntryPoint = "glfwSetWindowRefreshCallback")] public static extern IntPtr SetWindowRefreshCallback(IntPtr window, WindowFn f);
            [DllImport(Lib, EntryPoint = "glfwSetWindowFocusCallback")] public static extern IntPtr SetWindowFocusCallback(IntPtr window, FocusFn f);
            [DllImport(Lib, EntryPoint = "glfwSetCursorPosCallback")] public static extern IntPtr SetCursorPosCallback(IntPtr window, CursorFn f);
            [DllImport(Lib, EntryPoint = "glfwSetScrollCallback")] public static extern IntPtr SetScrollCallback(IntPtr window, CursorFn f);
            [DllImport(Lib, EntryPoint = "glfwSetMouseButtonCallback")] public static extern IntPtr SetMouseButtonCallback(IntPtr window, ButtonFn f);
            [DllImport(Lib, EntryPoint = "glfwSetKeyCallback")] public static extern IntPtr SetKeyCallback(IntPtr window, KeyFn f);
            [DllImport(Lib, EntryPoint = "glfwSetCharCallback")] public static extern IntPtr SetCharCallback(IntPtr window, CharFn f);

            public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

            static readonly Dictionary<int, Key> Keys = new Dictionary<int, Key>
            {
                [32] = Key.Space, [39] = Key.Quote, [44] = Key.Comma, [45] = Key.Minus, [46] = Key.Period,
                [47] = Key.Slash, [59] = Key.Semicolon, [61] = Key.Plus, [91] = Key.BracketLeft,
                [92] = Key.BackSlash, [93] = Key.BracketRight, [96] = Key.Tilde, [161] = Key.NonUSBackSlash,
                [256] = Key.Escape, [257] = Key.Enter, [258] = Key.Tab, [259] = Key.BackSpace,
                [260] = Key.Insert, [261] = Key.Delete, [262] = Key.Right, [263] = Key.Left,
                [264] = Key.Down, [265] = Key.Up, [266] = Key.PageUp, [267] = Key.PageDown,
                [268] = Key.Home, [269] = Key.End, [330] = Key.KeypadDecimal, [331] = Key.KeypadDivide,
                [332] = Key.KeypadMultiply, [333] = Key.KeypadMinus, [334] = Key.KeypadPlus,
                [335] = Key.Enter,
                [340] = Key.ShiftLeft, [341] = Key.ControlLeft, [342] = Key.AltLeft, [343] = Key.ControlLeft,
                [344] = Key.ShiftRight, [345] = Key.ControlRight, [346] = Key.AltRight, [347] = Key.ControlRight
            };

            public static Key ToKey(int key)
            {
                if (key >= 'A' && key <= 'Z') return Key.A + (key - 'A');
                if (key >= '0' && key <= '9') return Key.Number0 + (key - '0');
                if (key >= 290 && key <= 314) return Key.F1 + (key - 290);
                if (key >= 320 && key <= 329) return Key.Keypad0 + (key - 320);
                return Keys.TryGetValue(key, out var found) ? found : Key.Unknown;
            }
        }
    }
}
#endif
