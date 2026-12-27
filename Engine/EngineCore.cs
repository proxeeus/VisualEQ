using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using CollisionManager;
using NsimGui;
using NsimGui.Widgets;
using VisualEQ.Common;
using OpenTK;
using OpenTK.Graphics;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Input;
using static VisualEQ.Engine.Globals;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace VisualEQ.Engine
{
    public partial class EngineCore : GameWindow
    {
        bool DeferredEnabled;
        // Back-face culling for opaque geometry. On by default — CCW-front, cull
        // back. Toggle with F9 for regression testing (if a specific mesh's winding
        // is wrong, hitting F9 turns culling off session-wide so we can compare).
        bool _cullEnabled = true;
        // Foliage-hide toggle (F8). Skips draw calls for any Model whose IsFoliage
        // flag was set by the Loader (tree/pine/palm objects). Kunark zones drown
        // the editor view in trees; hiding them makes NPC/pathgrid editing usable.
        // Persists across zone swaps — F10 clears Models but not this preference,
        // so if you turn foliage off it stays off for the next zone too.
        bool _hideFoliage;

        public readonly Gui Gui;

        readonly List<Model> Models = new List<Model>();
        readonly List<AniModelInstance> AniModels = new List<AniModelInstance>();

        // Doors and the like. Not part of the collision mesh.
        public readonly List<Prop> Props = new List<Prop>();
        public bool PropsShown = true;

        readonly List<double> FrameTimes = new List<double>();
        readonly List<PointLight> Lights = new List<PointLight>();
        // Named water/lava/slime regions loaded from the zone's OES `regn` chunks. Empty
        // for zones that predate liquid-region detection. Public list — callers iterate
        // to render debug volumes, run point-in-region queries, or snap NPC Z to a surface.
        public readonly List<LiquidRegion> Regions = new List<LiquidRegion>();

        public double FPS => FrameTimes.Count == 0 ? 0 : 1 / (FrameTimes.Sum() / FrameTimes.Count);

        // For the View menu; the keys L, F9 and F8 change the same things.
        public bool DeferredLightingOn { get => DeferredEnabled; set => DeferredEnabled = value; }
        public bool BackfaceCullingOn { get => _cullEnabled; set => _cullEnabled = value; }
        public bool FoliageHidden { get => _hideFoliage; set => _hideFoliage = value; }

        Matrix4x4 ProjectionView;

        bool MouseLooking;
        (double, double) MouseBeforeLook;

        // Grid Mode double-click detection. Tracks the previous LMB-down frame time and
        // window coords; a subsequent LMB-down within threshold + within a few pixels
        // (both) is treated as a double-click. Only consulted when Controller.GridModeActive.
        float _lastLmbDownTime = -100f;
        int _lastLmbDownX;
        int _lastLmbDownY;
        const float GridModeDoubleClickSec = 0.4f;
        const int GridModeDoubleClickPx    = 6;

        // Set when the window is drawn on a virtual display and streamed to a browser (VNC),
        // as the Docker setup does. All of this is off unless the variables are set:
        //   VISUALEQ_REMOTE_DISPLAY=1  mouse-look follows the window's mouse-move events, because
        //                              a remote display has no raw mouse movement (GetState stays
        //                              at 0) and GetCursorState only refreshes on a click there.
        //                              Short clicks and key taps are held for one frame, see
        //                              ReleaseAfterFrame.
        //   VISUALEQ_MAX_FPS=<n>       frame limit, so software OpenGL doesn't use every core.
        static readonly bool RemoteDisplay =
            Environment.GetEnvironmentVariable("VISUALEQ_REMOTE_DISPLAY") == "1";
        static readonly double MinFrameMs =
            int.TryParse(Environment.GetEnvironmentVariable("VISUALEQ_MAX_FPS"), out var maxFps) && maxFps > 0
                ? 1000.0 / maxFps
                : 0;
        readonly System.Diagnostics.Stopwatch _frameLimiter = System.Diagnostics.Stopwatch.StartNew();

        void LimitFrameRate()
        {
            if (MinFrameMs <= 0) return;
            var wait = MinFrameMs - _frameLimiter.Elapsed.TotalMilliseconds;
            if (wait >= 1) System.Threading.Thread.Sleep((int)wait);
            _frameLimiter.Restart();
        }

        // ImGui looks at button and key state once per frame. Software OpenGL can draw as few as
        // 10-15 frames per second, so a quick click could start and end between two frames and
        // never be seen. With a remote display, such a release waits until a frame has been drawn.
        // Also on the Mac, where a trackpad tap can be pressed and released within one frame.
#if VISUALEQ_MAC
        const bool HoldShortInput = true;
#else
        static readonly bool HoldShortInput = RemoteDisplay;
#endif
        readonly HashSet<object> _pressedSinceFrame = new HashSet<object>();
        readonly Dictionary<object, Action> _lateReleases = new Dictionary<object, Action>();

        void PressGui(object input, Action press)
        {
            _pressedSinceFrame.Add(input);
            _lateReleases.Remove(input);
            press();
        }

        void ReleaseAfterFrame(object input, Action release)
        {
            if (HoldShortInput && _pressedSinceFrame.Contains(input))
                _lateReleases[input] = release;
            else
                release();
        }

        void RunLateReleases()
        {
            _pressedSinceFrame.Clear();
            foreach (var release in _lateReleases.Values) release();
            _lateReleases.Clear();
        }

#if VISUALEQ_MAC
        // MacGameWindow locks the hidden cursor and puts it back itself.
        (double X, double Y) MousePosition { get; set; }
        Vector2 MouseDelta => vec2((float)RawMousePosition.X, (float)RawMousePosition.Y);
#else
        (double X, double Y) MousePosition
        {
            get
            {
                var state = OpenTK.Input.Mouse.GetCursorState();
                return (state.X, state.Y);
            }
            set => OpenTK.Input.Mouse.SetPosition(value.X, value.Y);
        }

        Vector2 MouseDelta
        {
            get
            {
                if (RemoteDisplay) return _windowMouse;
                var state = OpenTK.Input.Mouse.GetState();
                return vec2(state.X, state.Y);
            }
        }
#endif

        Vector2 LastMouseDelta;
        Vector2 _windowMouse; // last MouseMove position; only read when RemoteDisplay is set

        // Reference to the controller that owns this engine
        public IController Controller { get; set; }

        // World-space bounding box of the collidable zone geometry. Null until the first
        // successful RebuildCollision. Consumed by ZonePointRenderer to size the wildcard
        // slab (a horizontal fill covering the whole zone at the wildcard row's Z).
        public (Vector3 Min, Vector3 Max)? ZoneBounds { get; private set; }

        // Waypoint editing runs alongside spawn selection — clicks near a candidate waypoint
        // engage this instead of ModelSelector.
        public WaypointEditor WaypointEditor { get; }

        // Zone-point handle editing. Same priority slot as WaypointEditor — clicks near a
        // zone-point handle take precedence over both waypoint and spawn selection so the
        // small handle icons don't get swallowed by an overlapping spawn model.
        public ZonePointEditor ZonePointEditor { get; }

        public PropEditor PropEditor { get; }

        // Where NPCs wander: the area of the picked one and, when they are all shown, the others.
        public AreaEditor AreaEditor { get; }
        AreaRenderer _areas;
        Box? _area;
        GroundMap _areaMap;
        IReadOnlyList<Box> _otherAreas = Array.Empty<Box>();
        public void SetAreas(Box? area, GroundMap map, IReadOnlyList<Box> others) => (_area, _areaMap, _otherAreas) = (area, map, others);
        SpawnMarkers _propLines, _propLinesOnTop;
        IReadOnlyList<(Vector3, Vector3, System.Numerics.Vector4)> _pendingPropLines, _pendingPropLinesOnTop;

        // `onTop` shows through walls and floors.
        public void SetPropLines(IReadOnlyList<(Vector3, Vector3, System.Numerics.Vector4)> lines, IReadOnlyList<(Vector3, Vector3, System.Numerics.Vector4)> onTop)
        {
            _pendingPropLines = lines;
            _pendingPropLinesOnTop = onTop;
        }

        void DrawPropLines()
        {
            if (_propLines == null) (_propLines, _propLinesOnTop) = (new SpawnMarkers(), new SpawnMarkers());
            if (_pendingPropLines != null)
            {
                _propLines.SetLines(_pendingPropLines);
                _propLinesOnTop.SetLines(_pendingPropLinesOnTop);
                _pendingPropLines = null;
            }
            _propLines.Draw(ProjectionView);
            GL.Disable(EnableCap.DepthTest);
            _propLinesOnTop.Draw(ProjectionView);
            GL.Enable(EnableCap.DepthTest);
        }

        void DrawProps(bool forward)
        {
            if (!PropsShown) return;
            foreach (var prop in Props)
                if (!prop.Unseen) prop.Model?.Model.Draw(ProjectionView, prop.Transform, forward);
        }

        // Spawn state indicators drawn after the forward pass. Lazily instantiated on the
        // first render frame (GL context guaranteed). Controller pushes lines via
        // SetSpawnMarkerLines; last-set data is reused if a frame doesn't provide new lines.
        SpawnMarkers _spawnMarkers;
        System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector4 Color)> _pendingMarkerLines;

        public void SetSpawnMarkerLines(System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector4)> lines) =>
            _pendingMarkerLines = lines;

        // Path grid overlay for the selected spawn. Same lifecycle as _spawnMarkers.
        PathGridRenderer _pathGrids;
        System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector4 Color)> _pendingPathGridLines, _pendingPathGridOnTop;

        // `onTop` shows through walls and floors.
        public void SetPathGridLines(System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector4)> lines,
            System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector4)> onTop = null)
        {
            _pendingPathGridLines = lines;
            _pendingPathGridOnTop = onTop;
        }

        // trilogy_zone_points volume overlay. Same lazy-instantiation + pending-buffer
        // pattern as SpawnMarkers/PathGridRenderer. Two buffers (lines + triangles) share
        // a single push call so the frame stays atomic.
        ZonePointRenderer _zonePoints;
        System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector4 Color)> _pendingZonePointLines;
        System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3 A, System.Numerics.Vector3 B, System.Numerics.Vector3 C, System.Numerics.Vector4 Color)> _pendingZonePointTris;

        public void SetZonePointPrimitives(
            System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector4)> lines,
            System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector3, System.Numerics.Vector4)> tris)
        {
            _pendingZonePointLines = lines;
            _pendingZonePointTris = tris;
        }

        // Whether we're currently dragging a model
        private bool ModelDragging = false;

        // Whether we're currently dragging a waypoint. Mutually exclusive with ModelDragging —
        // WaypointEditor gets first crack at MouseDown, and if it grabs the click ModelSelector
        // stays out of the way.
        private bool WaypointDragging = false;

        // Ditto for zone-point handle dragging. Priority chain (highest first):
        //   ZonePointEditor > WaypointEditor > ModelSelector.
        private bool ZonePointDragging = false;

        private bool PropDragging = false;
        private bool AreaDragging = false;

        // True while the user is drawing a new zone_point (drag-to-create). Intercepts
        // MouseMove so the preview updates in real time; released on MouseUp which
        // commits the insert. Higher priority than every selector — creation mode
        // completely overrides the normal click behaviour.
        private bool CreationDragging = false;

        // Make Width and Height properties publicly accessible
        public new int Width => base.Width;
        public new int Height => base.Height;

        // Size in real pixels, for GL.Viewport and framebuffers. Same as Width x Height except on
        // the Mac, where those are in points (a Retina display has 2 x 2 pixels per point).
#if !VISUALEQ_MAC
        public int FramebufferWidth => base.Width;
        public int FramebufferHeight => base.Height;
#endif
        const float GuiScale =
#if VISUALEQ_MAC
            1f;
#else
            1.5f;
#endif

#if !VISUALEQ_MAC
        // Win32 work-area query. Work area == primary monitor size minus taskbar,
        // start bar, and any other reserved system space. Setting the window bounds
        // to this rect gives the app the full usable region without overlapping the
        // taskbar. Only bound on Windows; on non-Windows (unlikely for this app but
        // possible via WSL/mono/etc.) TryFitToWorkArea just fails silently.
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SystemParametersInfo(uint uAction, uint uParam, ref Win32Rect lpvParam, uint fuWinIni);

        [StructLayout(LayoutKind.Sequential)]
        struct Win32Rect { public int Left, Top, Right, Bottom; }

        const uint SPI_GETWORKAREA = 0x0030;

        void TryFitToWorkArea()
        {
            try
            {
                var rect = new Win32Rect();
                if (!SystemParametersInfo(SPI_GETWORKAREA, 0, ref rect, 0)) return;

                var w = rect.Right - rect.Left;
                var h = rect.Bottom - rect.Top;
                if (w <= 0 || h <= 0) return;

                // Drop out of Maximized before repositioning — Maximized bounds
                // are locked to whatever the OS decided; setting X/Y/Width/Height
                // on a maximized window has no effect until we transition to Normal.
                WindowState = WindowState.Normal;
                X          = rect.Left;
                Y          = rect.Top;
                // Width/Height shadowed as read-only on EngineCore — go through base.
                base.Width  = w;
                base.Height = h;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EngineCore] TryFitToWorkArea failed: {ex.Message}");
            }
        }
#endif

#if VISUALEQ_MAC
        public EngineCore() : base(1280, 720, "VisualEQ")
        {
            var renderer = new GuiRenderer();
            Gui = new Gui(renderer);
            Resize += (_, e) => renderer.PixelScale = vec2((float)FramebufferWidth / Width, (float)FramebufferHeight / Height);
            var clipboard = ClipboardFunctions();
            Gui.UseMacConventions(clipboard.Get, clipboard.Set);
            Stopwatch.Start();
#else
        public EngineCore() : base(
            1280, 720, new GraphicsMode(new ColorFormat(8, 8, 8, 8), 16, 0), "VisualEQ",
            GameWindowFlags.Default, DisplayDevice.Default, 4, 1, GraphicsContextFlags.ForwardCompatible
        )
        {
            VSync = VSyncMode.Off;
            // Fill the primary display on launch so the menu and rendered scene get maximum space.
            WindowState = WindowState.Maximized;

            // Explicit fallback: some setups (notably Parallels ARM64) don't have
            // OpenTK's Maximized correctly stop at the taskbar's work area — the
            // window ends up covering the whole screen and the taskbar overlaps the
            // bottom N pixels of content. Query Win32 SPI_GETWORKAREA and clamp the
            // window bounds to the reported rect. This runs AFTER Maximized so on
            // setups where Maximized already did the right thing, this is a no-op
            // (bounds already match work area).
            TryFitToWorkArea();

            Stopwatch.Start();
            Gui = new Gui(new GuiRenderer());
#endif
            WaypointEditor = new WaypointEditor(this);
            ZonePointEditor = new ZonePointEditor(this);
            PropEditor = new PropEditor(this);
            AreaEditor = new AreaEditor(this);

            MouseMove += (_, e) =>
            {
                _windowMouse = vec2(e.X, e.Y);
                if (!MouseLooking)
                {
                    Gui.MousePosition = (e.X, e.Y);

                    if (CreationDragging)
                    {
                        var groundHit = ProjectMouseToGround(e.X, e.Y);
                        if (groundHit.HasValue) Controller?.OnCreationMouseMove(groundHit.Value);
                    }
                    else if (AreaDragging)
                    {
                        AreaEditor.UpdateDrag(e.X, e.Y);
                    }
                    else if (ZonePointDragging)
                    {
                        ZonePointEditor?.UpdateDrag(e.X, e.Y);
                    }
                    else if (WaypointDragging)
                    {
                        WaypointEditor?.UpdateDrag(e.X, e.Y);
                    }
                    else if (PropDragging)
                    {
                        PropEditor.UpdateDrag(e.X, e.Y);
                    }
                    else if (ModelDragging)
                    {
                        // Use dynamic to avoid type issues
                        dynamic modelSelector = Controller?.ModelSelector;
                        modelSelector?.UpdateDrag(e.X, e.Y);
                    }
                }
            };

            MouseDown += (_, e) =>
            {
                UpdateMouseButton(e.Button, true);

                // Handle selection and dragging with left mouse button when not in GUI.
                // Waypoint edits take precedence over spawn selection so clicking a waypoint
                // crosshair (which sits at the same screen area as a spawn model) doesn't
                // accidentally grab the spawn.
                if (e.Button == MouseButton.Left && !Gui.MouseWanted)
                {
                    // Creation mode overrides selectors entirely — a click while in draw
                    // mode always starts the ground-plane drag, never selects existing
                    // handles/spawns/waypoints.
                    if (Controller != null && Controller.IsCreationActive)
                    {
                        var groundHit = ProjectMouseToGround(e.X, e.Y);
                        if (groundHit.HasValue)
                        {
                            Controller.OnCreationMouseDown(groundHit.Value);
                            CreationDragging = true;
                        }
                        return;
                    }

                    if (AreaEditor.Click(e.X, e.Y))
                    {
                        AreaDragging = true;
                        return;
                    }

                    // Double-click detection — timing window (0.4s + 6px). First click of
                    // a pair still falls through to the selector chain below (so the
                    // user can click a waypoint / spawn to change context) — same
                    // pattern as Grid Mode.
                    var isDoubleClickTiming =
                        (FrameTime - _lastLmbDownTime) < GridModeDoubleClickSec
                        && Math.Abs(e.X - _lastLmbDownX) < GridModeDoubleClickPx
                        && Math.Abs(e.Y - _lastLmbDownY) < GridModeDoubleClickPx;
                    _lastLmbDownTime = FrameTime;
                    _lastLmbDownX    = e.X;
                    _lastLmbDownY    = e.Y;

                    if (isDoubleClickTiming && Controller != null && Collider != null)
                    {
                        var ctrlDown = KeyState.ContainsKey(Key.ControlLeft) || KeyState.ContainsKey(Key.ControlRight);

                        // Ctrl+double-click on terrain (outside Grid Mode) opens the
                        // NPC picker at the hit point. Ctrl+drag still works for
                        // freeze-Z drag because drag detection kicks in on the SECOND
                        // MouseDown's movement, not on the click itself.
                        if (ctrlDown && !Controller.GridModeActive)
                        {
                            var rayOrigin = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
                            var rayDir    = ScreenToWorldRay(e.X, e.Y);
                            var hit       = Collider.FindIntersection(rayOrigin, rayDir, 0.5f);
                            if (hit.HasValue)
                            {
                                Controller.OnCtrlDoubleClickTerrain(hit.Value.Item2);
                                return;
                            }
                        }
                        // Grid Mode double-click → place waypoint.
                        else if (Controller.GridModeActive)
                        {
                            var rayOrigin = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
                            var rayDir    = ScreenToWorldRay(e.X, e.Y);
                            var hit       = Collider.FindIntersection(rayOrigin, rayDir, 0.5f);
                            if (hit.HasValue)
                            {
                                Controller.OnGridModeDoubleClick(hit.Value.Item2);
                                return;
                            }
                        }
                    }

                    if (ZonePointEditor != null && ZonePointEditor.TrySelect(e.X, e.Y))
                    {
                        ZonePointDragging = true;
                        ZonePointEditor.StartDrag(e.X, e.Y);
                        return;
                    }

                    if (WaypointEditor != null && WaypointEditor.TrySelect(e.X, e.Y))
                    {
                        WaypointDragging = true;
                        WaypointEditor.StartDrag(e.X, e.Y);
                        return;
                    }

                    // Skip ModelSelector entirely in Grid Mode: its empty-ground path
                    // deselects the current model, which would drop the WaypointEditor's
                    // implicit "target grid" between the first and second click of a
                    // double-click pair. Cost: spawns aren't clickable in Grid Mode
                    // (user must exit to click spawns).
                    if (Controller != null && Controller.GridModeActive) return;

                    // A door or a spawn, whichever is in front.
                    var prop = PropEditor.Pick(e.X, e.Y);
                    if (prop != null)
                    {
                        dynamic spawns = Controller?.ModelSelector;
                        float? spawnDistance = spawns?.PickDistance(e.X, e.Y);
                        if (spawnDistance != null && spawnDistance < prop.Value.Distance) prop = null;
                    }
                    PropEditor.Click(prop?.Prop, e.X, e.Y);
                    if (prop != null)
                    {
                        PropDragging = true;
                        return;
                    }

                    dynamic modelSelector = Controller?.ModelSelector;
                    if (modelSelector?.TrySelect(e.X, e.Y) == true)
                    {
                        ModelDragging = true;
                        modelSelector?.StartDrag(e.X, e.Y);
                        // Selecting a new spawn should clear any prior waypoint sub-selection.
                        WaypointEditor?.ClearSelection();
                    }
                    else AreaEditor.ClickGround(e.X, e.Y);
                }
            };

            MouseUp += (_, e) =>
            {
                UpdateMouseButton(e.Button, false);

                if (e.Button == MouseButton.Left && CreationDragging)
                {
                    CreationDragging = false;
                    Controller?.OnCreationMouseUp();
                    return;
                }

                if (e.Button == MouseButton.Left && AreaDragging)
                {
                    AreaDragging = false;
                    AreaEditor.StopDrag();
                    return;
                }

                if (e.Button == MouseButton.Left && ZonePointDragging)
                {
                    ZonePointDragging = false;
                    ZonePointEditor?.StopDrag();
                    return;
                }

                if (e.Button == MouseButton.Left && WaypointDragging)
                {
                    WaypointDragging = false;
                    WaypointEditor?.StopDrag();
                    return;
                }

                if (e.Button == MouseButton.Left && PropDragging)
                {
                    PropDragging = false;
                    PropEditor.StopDrag();
                    return;
                }

                // Stop dragging on mouse up
                if (e.Button == MouseButton.Left && ModelDragging)
                {
                    ModelDragging = false;
                    dynamic modelSelector = Controller?.ModelSelector;
                    modelSelector?.StopDrag();
                }
            };
            MouseWheel += (_, e) =>
            {
                if (ZonePointDragging)
                {
                    ZonePointEditor?.AdjustDragDepth(e.Delta * 2.0f);
                }
                else if (WaypointDragging)
                {
                    WaypointEditor?.AdjustDragDepth(e.Delta * 2.0f);
                }
                else if (PropDragging)
                {
                    PropEditor.AdjustHeight(e.Delta);
                }
                else if (ModelDragging)
                {
                    // Use mouse wheel to adjust depth while dragging
                    dynamic modelSelector = Controller?.ModelSelector;
                    modelSelector?.AdjustDragDepth(e.Delta * 2.0f); // Scale the effect for better control
                }
                else
                {
                    // Normal mouse wheel handling
                    Gui.WheelDelta += e.Delta;
                }
            };

            Resize += (_, e) =>
            {
                Gui.Dimensions = new Vector2(Width, Height);
                Gui.Scale = new Vector2(GuiScale);
                ProjectionMat = Matrix4x4.CreatePerspectiveFieldOfView(45 * (MathF.PI / 180), (float)Width / Height, 1, 5000);
            };

            // ImGui key map: GuiKey index → OpenTK Key int value (obtained via reflection).
            // GuiKey enum: Tab=0, LeftArrow=1, RightArrow=2, UpArrow=3, DownArrow=4,
            //              PageUp=5, PageDown=6, Home=7, End=8, Delete=9, Backspace=10,
            //              Enter=11, Escape=12, A=13, C=14, V=15, X=16, Y=17, Z=18
            Gui.SetKeyMap(0,  (int)Key.Tab);
            Gui.SetKeyMap(1,  (int)Key.Left);
            Gui.SetKeyMap(2,  (int)Key.Right);
            Gui.SetKeyMap(3,  (int)Key.Up);
            Gui.SetKeyMap(4,  (int)Key.Down);
            Gui.SetKeyMap(5,  (int)Key.PageUp);
            Gui.SetKeyMap(6,  (int)Key.PageDown);
            Gui.SetKeyMap(7,  (int)Key.Home);
            Gui.SetKeyMap(8,  (int)Key.End);
            Gui.SetKeyMap(9,  (int)Key.Delete);
            Gui.SetKeyMap(10, (int)Key.BackSpace);
            Gui.SetKeyMap(11, (int)Key.Enter);
            Gui.SetKeyMap(12, (int)Key.Escape);
            Gui.SetKeyMap(13, (int)Key.A);
            Gui.SetKeyMap(14, (int)Key.C);
            Gui.SetKeyMap(15, (int)Key.V);
            Gui.SetKeyMap(16, (int)Key.X);
            Gui.SetKeyMap(17, (int)Key.Y);
            Gui.SetKeyMap(18, (int)Key.Z);

            // Forward typed characters to ImGui so InputText fields receive input.
            KeyPress += (_, e) => Gui.HandleChar(e.KeyChar);
        }

        public void AddLight(Vector3 pos, float radius, float attenuation, Vector3 color) =>
            Lights.Add(new PointLight(pos, radius, attenuation, color));

        public void Add(Model model) => Models.Add(model);
        public void Add(AniModelInstance modelInstance) => AniModels.Add(modelInstance);
        public bool Remove(AniModelInstance modelInstance) => AniModels.Remove(modelInstance);

        public void AddRegion(string name, byte kind, Vector3 min, Vector3 max) =>
            Regions.Add(new LiquidRegion(name, kind, min, max));

        // Read accessors used by the Controller's zone snapshot cache (Slice 2). The cache
        // holds the same Model/PointLight/LiquidRegion instances across F10 → re-visit so
        // the OES parse + GL upload + collision octree rebuild all get skipped.
        public IReadOnlyList<Model> StaticModels => Models;
        public IReadOnlyList<PointLight> PointLights => Lights;

        // Bulk restore path — re-adds the exact Model/PointLight/LiquidRegion instances the
        // caller previously captured (their underlying Vao/Buffer GL handles remain valid on
        // the device since ClearScene only clears the C# reference lists). Also stamps
        // Globals.Collider + ZoneBounds so RebuildCollision doesn't need to run. Must be
        // called on the GL thread — same rule as any other Engine mutation.
        public void RestoreScene(
            IEnumerable<Model> models,
            IEnumerable<PointLight> lights,
            IEnumerable<LiquidRegion> regions,
            CollisionHelper collider,
            (Vector3 Min, Vector3 Max)? zoneBounds)
        {
            foreach (var m in models) Models.Add(m);
            foreach (var l in lights) Lights.Add(l);
            foreach (var r in regions) Regions.Add(r);
            Globals.Collider = collider;
            ZoneBounds = zoneBounds;
        }

        // Given a SCENE-space (X, Y) query point, returns the top-Z of the highest region
        // of the requested kind whose XY footprint contains the point. Multiple overlapping
        // pools use the highest surface — matches the intuition of a boat floating on the
        // topmost water. Returns false when no region contains the point.
        //
        // IMPORTANT: inputs are SCENE coords, not DB coords. Region AABBs are stamped from
        // raw WLD vertex positions loaded straight into scene space (Identity transform in
        // Loader.LoadZoneFile), so their X/Y axes match sp.Model.Position, NOT spawn2.x/y.
        // Callers with DB-space coords must swap X↔Y at the call site — e.g. for a waypoint
        // whose fields are DB-space, pass (wp.Y, wp.X). See RenderSpawnSnapToWater and
        // RenderWaypointSnapToWater for the axis dance.
        public bool TryGetLiquidSurfaceZAt(float sceneX, float sceneY, byte kind, out float surfaceZ)
        {
            surfaceZ = float.MinValue;
            var found = false;
            foreach (var r in Regions)
            {
                if (r.Kind != kind) continue;
                if (sceneX < r.Min.X || sceneX > r.Max.X) continue;
                if (sceneY < r.Min.Y || sceneY > r.Max.Y) continue;
                if (!found || r.Max.Z > surfaceZ)
                {
                    surfaceZ = r.Max.Z;
                    found = true;
                }
            }
            return found;
        }

        // Fallback for entities outside every region's XY footprint. Classic EQ freporte
        // only meshes the harbor water plane — the surrounding "sea" is skybox with no
        // walkable water. If a zone has ANY water at all, return the top-Z of the region
        // whose center is closest to the query point (Chebyshev distance). Inputs are
        // SCENE coords, same as TryGetLiquidSurfaceZAt.
        public bool TryGetNearestLiquidSurfaceZ(float sceneX, float sceneY, byte kind,
            out float surfaceZ, out string regionName, out float distance)
        {
            surfaceZ   = 0f;
            regionName = null;
            distance   = float.MaxValue;
            LiquidRegion best = null;
            foreach (var r in Regions)
            {
                if (r.Kind != kind) continue;
                var cx = (r.Min.X + r.Max.X) * 0.5f;
                var cy = (r.Min.Y + r.Max.Y) * 0.5f;
                var d = System.MathF.Max(System.MathF.Abs(sceneX - cx), System.MathF.Abs(sceneY - cy));
                if (d < distance)
                {
                    distance   = d;
                    best       = r;
                }
            }
            if (best == null) return false;
            surfaceZ   = best.Max.Z;
            regionName = best.Name;
            return true;
        }

        public void Start()
        {
            // Boot with an empty collider so the engine can run before a zone is loaded.
            // Each LoadZone call rebuilds the octree from the newly-loaded meshes. With a zone name as
            // argument that was already.
            if (Collider == null) Collider = new CollisionHelper(new Octree(new CollisionManager.Mesh(new List<Triangle>()), 250));
            Run();
        }

        // Earliest possible hook for a window-X-click. Flush persistent state
        // (edit buffer) then TerminateProcess — OS reclaims the GL context, the
        // heap, all sockets. No finalizer thread, no GL.Delete calls, no OpenTK
        // shutdown dance. Long editing sessions with tens of thousands of live
        // GL wrapper objects were making the "graceful" shutdown paths take
        // several seconds each; this is measured in milliseconds regardless.
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel) return;
            HardExit();
        }

        // Also hook OnUnload so the Tilde-key Exit() path (which doesn't go through
        // OnClosing) still gets the flush + kill. Whichever hook fires first wins.
        protected override void OnUnload(EventArgs e)
        {
            HardExit();
            base.OnUnload(e);
        }

        void HardExit()
        {
            try { Controller?.Shutdown(); }
            catch (Exception ex) { Console.WriteLine($"[EngineCore.HardExit] shutdown failed: {ex.Message}"); }
            try { System.Diagnostics.Process.GetCurrentProcess().Kill(); }
            catch { }
        }

        // Rebuilds the collision octree from the currently-loaded static, collidable meshes.
        // Call after loading (or swapping) a zone.
        public void RebuildCollision()
        {
            var ot = new List<Triangle>();
            Console.WriteLine("Building mesh for physics");
            foreach (var model in Models)
            {
                if (!model.IsFixed) continue;
                foreach (var mesh in model.Meshes)
                {
                    if (!mesh.IsCollidable) continue;
                    ot.AddRange(mesh.PhysicsMesh);
                }
            }

            Console.WriteLine($"Building octree for {ot.Count} triangles");
            var collMesh = new CollisionManager.Mesh(ot);
            Collider = new CollisionHelper(new Octree(collMesh, 250));
            if (ot.Count > 0)
                ZoneBounds = (collMesh.BoundingBox.Min, collMesh.BoundingBox.Max);
            else
                ZoneBounds = null;
            Console.WriteLine("Built octree");
        }

        // Drops all scene content so a new zone can be loaded on top.
        public void ClearScene()
        {
            Models.Clear();
            Props.Clear();
            AniModels.Clear();
            Lights.Clear();
            Regions.Clear();
        }

        // Projects a screen-space mouse position onto the "ground" — a downward probe
        // from a high altitude through the mouse's XY ray-plane intersection at camera Z.
        // Returns the collider hit's Z if any, else the camera Z. Used by the drag-to-
        // create pipeline to compute where in-world the user is drawing.
        public Vector3? ProjectMouseToGround(int mouseX, int mouseY)
        {
            var eye = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var rayDir = ScreenToWorldRay(mouseX, mouseY);

            // Cast into the ground plane at the camera's height — gives us the XY point
            // the user is aiming at. Then probe straight down from high altitude for the
            // actual ground Z so the box/plane sits on the surface.
            var groundNormal = new Vector3(0, 0, 1);
            var denom = Vector3.Dot(rayDir, groundNormal);
            if (Math.Abs(denom) < 0.0001f) return null;
            var t = (Camera.Position.Z - Vector3.Dot(eye, groundNormal)) / denom;
            if (t <= 0) return null;
            var xy = eye + rayDir * t;

            float z = xy.Z;
            if (Collider != null)
            {
                var probe = new Vector3(xy.X, xy.Y, 5000f);
                var hit = Collider.FindIntersection(probe, new Vector3(0, 0, -1), 0.5f);
                if (hit.HasValue) z = hit.Value.Item2.Z;
            }
            return new Vector3(xy.X, xy.Y, z);
        }

        // Casts a ray from the current mouse cursor into the scene and, if it hits a
        // collider triangle, tells the camera to fly there. Landing altitude offset is
        // small (12 units above the hit) so ground-level physics doesn't fight the
        // arrival for long, but you're not underground either. No-op when the cursor is
        // over sky, over the GUI, or when there's no collider (pre-zone-load).
        void FlyToCursor()
        {
            if (Collider == null) return;
            if (Gui.MouseWanted) return;

            var (mx, my) = Gui.MousePosition;
            var rayOrigin = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var rayDir    = ScreenToWorldRay(mx, my);

            var hit = Collider.FindIntersection(rayOrigin, rayDir, 0.5f);
            if (!hit.HasValue) return;

            var target = hit.Value.Item2 + new Vector3(0, 0, 12f);
            Camera.FlyTo(target);
        }

        // Screen → world ray. Same math as ZonePointEditor/WaypointEditor use internally.
        public (Vector3 Eye, Vector3 Way) MouseRay(int mouseX, int mouseY) =>
            (Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight), ScreenToWorldRay(mouseX, mouseY));

        Vector3 ScreenToWorldRay(int mouseX, int mouseY)
        {
            float ndcX = 2f * mouseX / Width - 1f;
            float ndcY = 1f - 2f * mouseY / Height;
            var rayClip = new System.Numerics.Vector4(ndcX, ndcY, -1f, 1f);
            Matrix4x4.Invert(ProjectionMat, out var invProj);
            var rayView = System.Numerics.Vector4.Transform(rayClip, invProj);
            rayView = new System.Numerics.Vector4(rayView.X, rayView.Y, -1f, 0f);
            Matrix4x4.Invert(FpsCamera.Matrix, out var invView);
            var rayWorld = System.Numerics.Vector4.Transform(rayView, invView);
            return Vector3.Normalize(new Vector3(rayWorld.X, rayWorld.Y, rayWorld.Z));
        }

        void UpdateMouseButton(MouseButton button, bool state)
        {
            switch (button)
            {
                case MouseButton.Left:
                    if (state) PressGui(button, () => Gui.MouseLeft = true);
                    else ReleaseAfterFrame(button, () => Gui.MouseLeft = false);
                    break;
                case MouseButton.Right:
                    if (Gui.MouseWanted)
                    {
                        if (state) PressGui(button, () => Gui.MouseRight = true);
                        else ReleaseAfterFrame(button, () => Gui.MouseRight = false);
                    }
                    else
                    {
                        if (state)
                        {
                            MouseLooking = true;
                            MouseBeforeLook = MousePosition;
                            CursorVisible = false;
                            LastMouseDelta = MouseDelta;
                            // Release any active NPC-editor look-lock the instant the user
                            // grabs mouse-look. Otherwise the "any keyboard/mouse-drag
                            // releases" spec depends on the user actually moving the mouse
                            // — a right-click-hold with no movement would leave Update()
                            // re-asserting the lock and fighting subsequent tiny deltas.
                            Camera?.ClearLookLock();
                        }
                        else
                        {
                            MouseLooking = false;
                            CursorVisible = true;
                            MousePosition = MouseBeforeLook;
                        }
                    }
                    break;
            }
        }

        readonly Dictionary<Key, bool> KeyState = new Dictionary<Key, bool>();

        protected override void OnKeyDown(KeyboardKeyEventArgs e)
        {
            // Always update ImGui key state so text editing works.
            Gui.SetModifiers(e.Control, e.Shift, e.Alt);
            var key = e.Key; // e is reused by OpenTK for the next event
            PressGui(key, () => Gui.SetKeyDown((int)key, true));

            // Don't drive camera or trigger game actions while a text field has focus.
            if (Gui.KeyboardWanted) return;

            // Ctrl+ combos are always modifier gestures — never propagate to camera movement.
            // Undo maps to Ctrl+Z on QWERTY, which arrives here as Key.W on AZERTY (Windows
            // layout-independent VK codes: physical top-left of the top letter row is Key.W
            // regardless of the layout label). We accept both so both layouts get real Ctrl+Z.
            // Redo (Ctrl+Y) works from both layouts because Y sits at the same physical spot.
            if (e.Control && !e.Shift && !e.Alt)
            {
                // Record the Ctrl key itself so GetPressedKeys() reports it — used by
                // drag modifiers (e.g. ModelSelector's freeze-Z). Without this, pressing
                // Ctrl alone (e.Key == Key.ControlLeft, e.Control == true) hits the early
                // return and never lands in KeyState.
                if (e.Key == Key.ControlLeft || e.Key == Key.ControlRight)
                    KeyState[e.Key] = true;
                if (e.Key == Key.Z || e.Key == Key.W) { Controller?.TryUndo(); return; }
                if (e.Key == Key.Y)                  { Controller?.TryRedo(); return; }
                if (e.Key == Key.D)                  { Controller?.DuplicateSelected(); return; }
                return; // consume unrecognized Ctrl+* so camera never sees the key
            }

            switch (e.Key)
            {
                case Key.L:
                    DeferredEnabled = !DeferredEnabled;
                    break;
                case Key.F9:
                    _cullEnabled = !_cullEnabled;
                    Console.WriteLine($"[Engine] Back-face culling {(_cullEnabled ? "ON" : "OFF")}");
                    break;
                case Key.F8:
                    _hideFoliage = !_hideFoliage;
                    Console.WriteLine($"[Engine] Foliage {(_hideFoliage ? "HIDDEN" : "VISIBLE")}");
                    break;
                case Key.F1:
                    Controller?.ToggleHelp();
                    break;
                case Key.Space:
                    // Fly-to-cursor: raycast from the mouse into the scene, warp the camera
                    // to hover above the hit point. Replaces the vestigial jump behavior —
                    // useful nav for big zones (oot, sf, feerrott) where WASD is too slow.
                    FlyToCursor();
                    break;
                case Key.P:
                    PhysicsEnabled = !PhysicsEnabled;
                    break;
                case Key.F10:
                    // Return to main menu — Controller may prompt if there are unsaved edits.
                    Controller?.RequestClearCurrentZone();
                    break;
                case Key.E:
                    // Toggle edit mode. Only meaningful while a zone is loaded.
                    Controller?.ToggleEditMode();
                    break;
                case Key.Escape:
                    // Priority: exit grid mode → cancel creation → cancel drag → clear selection.
                    if (Controller != null && Controller.GridModeActive)
                    {
                        Controller.ExitGridMode();
                        break;
                    }
                    if (Controller != null && Controller.IsCreationActive)
                    {
                        Controller.CancelCreation();
                        CreationDragging = false;
                        break;
                    }
                    if (AreaEditor.Cancel())
                    {
                        AreaDragging = false;
                        break;
                    }
                    if (ZonePointDragging)
                    {
                        ZonePointEditor?.CancelDrag();
                        ZonePointDragging = false;
                        break;
                    }
                    if (WaypointDragging)
                    {
                        WaypointEditor?.CancelDrag();
                        WaypointDragging = false;
                        break;
                    }
                    if (PropDragging)
                    {
                        PropEditor.CancelDrag();
                        PropDragging = false;
                        break;
                    }
                    if (ModelDragging)
                    {
                        dynamic modelSelector = Controller?.ModelSelector;
                        modelSelector?.CancelDrag();
                        ModelDragging = false;
                        break;
                    }
                    Controller?.ClearSelection();
                    break;
                case Key.F:
                    // Frame selection: fly camera to the currently-selected spawn using the
                    // same wall-aware vantage as sidebar list-click. No-op when nothing's
                    // selected. Fires the FrameSelectionRequested event so Controller can
                    // resolve target + perform the fly-to.
                    Controller?.FrameSelection();
                    break;
                case Key.Delete:
                    // Marks the currently-selected spawn as pending-delete. Gated on edit
                    // mode inside Controller so the hotkey doesn't fire in read-only
                    // sessions. Ctrl+Z brings it back until it is saved.
                    Controller?.DeleteSelectedSpawn();
                    break;
                default:
                    KeyState[e.Key] = true;
                    break;
            }
        }

        protected override void OnKeyUp(KeyboardKeyEventArgs e)
        {
            var key = e.Key;
            ReleaseAfterFrame(key, () => Gui.SetKeyDown((int)key, false));
            Gui.SetModifiers(e.Control, e.Shift, e.Alt);
            KeyState.Remove(e.Key);
        }

        // Method to expose pressed keys (simpler implementation)
        public IEnumerable<Key> GetPressedKeys()
        {
            // Create a copy to avoid any potential collection modification issues
            return new List<Key>(KeyState.Keys);
        }

        protected override void OnUpdateFrame(FrameEventArgs e)
        {
            var movement = vec3();
            var movescale = KeyState.Keys.Contains(Key.ShiftLeft) ? 250 : 75;
            var pitchscale = 1.25f;
            var yawscale = 1.25f;
            // Skip camera movement while ImGui has keyboard focus (user is typing in a field).
            if (!Gui.KeyboardWanted)
            foreach (var key in KeyState.Keys)
                switch (key)
                {
                    case Key.W:
                        movement += vec3(0, (float)e.Time * movescale, 0);
                        break;
                    case Key.S:
                        movement += vec3(0, (float)-e.Time * movescale, 0);
                        break;
                    case Key.A:
                        movement += vec3((float)-e.Time * movescale, 0, 0);
                        break;
                    case Key.D:
                        movement += vec3((float)e.Time * movescale, 0, 0);
                        break;
                    case Key.Up:
                        Camera.Look((float)e.Time * yawscale, 0);
                        break;
                    case Key.Down:
                        Camera.Look((float)-e.Time * yawscale, 0);
                        break;
                    case Key.Left:
                        Camera.Look(0, (float)e.Time * pitchscale);
                        break;
                    case Key.Right:
                        Camera.Look(0, (float)-e.Time * pitchscale);
                        break;
                    case Key.Home:
                        Camera.Position.Z = 1000;
                        break;
                    case Key.Tilde:
                        Exit();
                        break;
                }
            if (movement.Length() > 0)
                Camera.Move(movement);
            var mdelta = MouseDelta - LastMouseDelta;
            LastMouseDelta = MouseDelta;
            if (MouseLooking && (mdelta.X != 0 || mdelta.Y != 0))
            {
                var oscale = -0.005f;
                Camera.Look(mdelta.Y * pitchscale * oscale, mdelta.X * yawscale * oscale);
            }

            Camera.Update((float)e.Time);

            UpdateWindowTitle();

            base.OnUpdateFrame(e);
        }

        // Refresh the window title with the current zone + EQ-space camera coords so
        // the user can copy /loc-style values straight into DB fields. Throttled to
        // ~5 Hz — Win32 SetWindowText is a synchronous IPC and running it every frame
        // wastes cycles even though it's cheap. Camera.Position is scene-space; EQ
        // convention is X = pos.Y, Y = pos.X (see CLAUDE.md §8).
        float _titleNextUpdate;
        string _lastTitle;
        void UpdateWindowTitle()
        {
            if (Time < _titleNextUpdate) return;
            _titleNextUpdate = Time + 0.2f;

            var zone = Controller?.CurrentZoneName ?? "(no zone)";
            var pos  = Camera.Position;
            var title = $"VisualEQ — {zone}  X={pos.Y:F1}  Y={pos.X:F1}  Z={pos.Z:F1}";
            if (title == _lastTitle) return;
            _lastTitle = title;
            Title = title;
        }

        int _diagFrameCount = 0;

        protected override void OnRenderFrame(FrameEventArgs e)
        {
            GLTrash.Empty();

            FrameTime = Time;
            if (FrameTimes.Count == 200)
                FrameTimes.RemoveAt(0);
            FrameTimes.Add(e.Time);

            bool diag = _diagFrameCount++ == 0;

            if (diag)
            {
                Console.WriteLine($"[DIAG] Models={Models.Count} AniModels={AniModels.Count} DeferredEnabled={DeferredEnabled}");
                Console.WriteLine($"[DIAG] Width={Width} Height={Height}");
                Console.WriteLine($"[DIAG] GL_VERSION={GL.GetString(StringName.Version)}");
                Console.WriteLine($"[DIAG] GL_RENDERER={GL.GetString(StringName.Renderer)}");
            }

            ProjectionView = FpsCamera.Matrix * ProjectionMat;

            if (diag)
            {
                // Log view matrix to verify camera is set up (all zeros = Update not called yet)
                Console.WriteLine($"[DIAG] ProjView[0]={ProjectionView.M11:F4},{ProjectionView.M12:F4},{ProjectionView.M13:F4},{ProjectionView.M14:F4}");
                Console.WriteLine($"[DIAG] ProjView[3]={ProjectionView.M41:F4},{ProjectionView.M42:F4},{ProjectionView.M43:F4},{ProjectionView.M44:F4}");
                Console.WriteLine($"[DIAG] CamPos={Camera.Position.X:F1},{Camera.Position.Y:F1},{Camera.Position.Z:F1}");
                GL.GetError(); // flush any pre-existing errors
            }

            if (DeferredEnabled)
            {
                SetupDeferredPathway();
                NoProfile("Deferred render", RenderDeferredPathway);
            }

            NoProfile("Forward render", () =>
            {
                if (!DeferredEnabled)
                {
                    GL.Viewport(0, 0, FramebufferWidth, FramebufferHeight);
                    GL.ClearColor(0, 0, 0, 1);
                    GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

                    // Cull back faces of opaque geometry — halves fragment work for
                    // closed meshes (zone walls, characters, ships, objects). Both
                    // ConverterCore.GenerateAnimatedMeshes / GenerateStaticMesh AND
                    // the zone-mesh Bake path emit CCW-front triangles (character
                    // meshes explicitly swap winding for this; zone meshes come from
                    // Fragment36 already CCW). GL default FrontFace=CCW so no
                    // explicit call needed. F9 toggles for regressions during
                    // testing — persist the state on _cullEnabled so we don't have
                    // to re-decide per frame.
                    if (_cullEnabled) GL.Enable(EnableCap.CullFace);
                    else GL.Disable(EnableCap.CullFace);
                    GL.Disable(EnableCap.Blend);
                    GL.Enable(EnableCap.DepthTest);
                    Models.ForEach(model => { if (!_hideFoliage || !model.IsFoliage) model.Draw(ProjectionView, forward: false); });
                    DrawProps(forward: false);
                    AniModels.ForEach(model => model.Draw(ProjectionView, forward: false));
                    if (diag)
                        Console.WriteLine($"[DIAG] GL error after deferred-pass draw={GL.GetError()}");
                }
                // Forward pass draws transparent / masked materials (sails, foliage,
                // ghost effects). Those typically want two-sided rendering so a sail
                // seen from behind still shows the front-facing cloth pixels — leave
                // culling OFF here regardless of the deferred-pass state.
                GL.Disable(EnableCap.CullFace);
                GL.Enable(EnableCap.Blend);
                GL.BlendFunc(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha);
                GL.Enable(EnableCap.DepthTest);
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.DepthMask(false);
                Models.ForEach(model => { if (!_hideFoliage || !model.IsFoliage) model.Draw(ProjectionView, forward: true); });
                DrawProps(forward: true);
                AniModels.ForEach(model => model.Draw(ProjectionView, forward: true));
                GL.DepthMask(true);
                if (diag)
                    Console.WriteLine($"[DIAG] GL error after forward-pass draw={GL.GetError()}");
                GL.Finish();
            });

            if (_areas == null) _areas = new AreaRenderer();
            _areas.Draw(ProjectionView, Models, _area, _areaMap, _otherAreas);

            // Spawn state indicators (colored vertical lines above placeholder / dirty /
            // selected spawns). Lazily created on first render frame — GL context safe here.
            if (_spawnMarkers == null) _spawnMarkers = new SpawnMarkers();
            if (_pendingMarkerLines != null)
            {
                _spawnMarkers.SetLines(_pendingMarkerLines);
                _pendingMarkerLines = null;
            }
            _spawnMarkers.Draw(ProjectionView);

            // Path grid overlay (waypoints + connecting lines for the selected spawn).
            if (_pathGrids == null) _pathGrids = new PathGridRenderer();
            if (_pendingPathGridLines != null)
            {
                _pathGrids.SetLines(_pendingPathGridLines, _pendingPathGridOnTop);
                _pendingPathGridLines = null;
            }
            _pathGrids.Draw(ProjectionView, new System.Numerics.Vector2(FramebufferWidth, FramebufferHeight));

            // Zone-point trigger volumes.
            if (_zonePoints == null) _zonePoints = new ZonePointRenderer();
            if (_pendingZonePointLines != null)
            {
                _zonePoints.SetLines(_pendingZonePointLines);
                _pendingZonePointLines = null;
            }
            if (_pendingZonePointTris != null)
            {
                _zonePoints.SetTriangles(_pendingZonePointTris);
                _pendingZonePointTris = null;
            }
            _zonePoints.Draw(ProjectionView);

            DrawPropLines();

            Debugging.Draw(ProjectionView);

            Gui.Render((float)e.Time);
            RunLateReleases();

            SwapBuffers();
            LimitFrameRate();
        }
    }
}
