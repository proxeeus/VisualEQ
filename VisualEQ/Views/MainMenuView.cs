using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using ImGuiNET;
using NsimGui;
using NsimGui.Widgets;
using VisualEQ.EditSystem;
using VisualEQ.Settings;

namespace VisualEQ.Views
{
    // Full-screen main menu shown when no zone is loaded. Lists the zones of the EverQuest
    // client and exposes settings shortcuts.
    public class MainMenuView : BaseView
    {
        private readonly MainMenuWidget _widget;

        public MainMenuView(Controller controller) : base(controller)
        {
            _widget = new MainMenuWidget(controller);
        }

        public override void Setup(Gui gui)
        {
            gui.Add(_widget);
        }
    }

    internal class MainMenuWidget : BaseWidget
    {
        private readonly Controller _controller;
        private readonly DatabaseFormWidget _dbForm;

        private readonly byte[] _eqPath  = new byte[512];
        private readonly byte[] _questsPath = new byte[512];
        private readonly byte[] _filter  = new byte[64];

        private IReadOnlyList<string> Zones => _controller.Assets.Zones;

        private string _status = "";
        private bool   _statusOk;

        // Zone-load state machine. Mesh/AnimatedMesh constructors upload to GL immediately,
        // so the load must happen on the GL thread. To animate a progress bar between the
        // stages, we run one phase per frame — each frame paints the current progress, then
        // executes that phase's blocking work before returning.
        //
        // LoadGeometry and LoadDefault still block their whole frame (single monolithic
        // calls), but SpawnLoadChunk is repeated across many frames with a small chunk of
        // records per frame → the bar sweeps smoothly from ~68% to 98% for that phase.
        private enum LoadPhase
        {
            None,
            PaintMessage,
            ClearScene,
            LoadGeometry,
            LoadDefault,
            FetchSpawns,
            SpawnLoadChunk,
            FinishSpawns,
            CheckRecovery,   // 5.2 — detect pending buffer, show modal if non-empty
            Done
        }
        private const int SpawnLoadChunkSize = 10;
        private LoadPhase _loadPhase = LoadPhase.None;
        private string _loadingZone;
        private float _loadProgress;
        private string _loadLabel = "";

        // Recovery modal state during LoadPhase.CheckRecovery.
        private bool _recoveryChecked;
        private bool _recoveryModalActive;
        private EditBuffer _recoveryBuffer;

        public MainMenuWidget(Controller controller)
        {
            _controller = controller;
            _dbForm = new DatabaseFormWidget(controller);
            Write(_eqPath, controller.Settings.EqInstallPath ?? "");
            Write(_questsPath, controller.Settings.QuestsPath ?? "");
        }

        public override void Render(Gui gui)
        {
            // On the way from one zone to the next (Controller.GoToOtherEnd).
            if (_controller.CurrentZoneName == null && _loadPhase == LoadPhase.None && _controller.NextZone != null)
                BeginLoad(_controller.NextZone);

            // Menu is hidden once a zone is loaded (unless a load is in flight).
            if (_controller.CurrentZoneName != null && _loadPhase == LoadPhase.None) return;

            // During load: only render the centered loading dialog. The main menu is hidden.
            if (_loadPhase != LoadPhase.None)
            {
                RenderLoadingDialog(gui);
                AdvanceLoadPhase();
                return;
            }

            ImGui.SetNextWindowSize(new Vector2(520, 560), Condition.FirstUseEver);
            ImGui.SetNextWindowPos(new Vector2(60, 60), Condition.FirstUseEver, Vector2.Zero);

            ImGui.BeginWindow($"VisualEQ###{Id}");

            ImGui.Text("VisualEQ - spawn editor for EQEmu");
            ImGui.Text("Tip: press F10 while a zone is loaded to return here.");
            ImGui.Separator();

            RenderRecentZonesSection();
            RenderZonesSection();
            RenderSettingsSection();

            if (_status != "")
            {
                ImGui.Separator();
                var col = _statusOk
                    ? new Vector4(0.2f, 0.9f, 0.2f, 1f)
                    : new Vector4(0.9f, 0.2f, 0.2f, 1f);
                ImGui.Text(_status, col);
            }

            ImGui.EndWindow();
        }

        // Recent zones — newest first, capped at AppSettings.RecentZonesMax.
        // Zones the client doesn't have are left out. Rendered above Available Zones because the daily edit
        // workflow is "swap between the 2-3 zones I'm currently working on."
        void RenderRecentZonesSection()
        {
            var recent = _controller.Settings.RecentZones;
            if (recent == null || recent.Count == 0) return;

            var visible = recent.Where(_controller.Assets.HasZone).ToList();
            if (visible.Count == 0) return;

            if (!ImGui.CollapsingHeader($"Recent ({visible.Count})###{Id}rz", TreeNodeFlags.DefaultOpen))
                return;

            foreach (var name in visible)
            {
                if (ImGui.Selectable($"{name}###{Id}rz_{name}"))
                    BeginLoad(name);
            }
        }

        void RenderZonesSection()
        {
            if (!ImGui.CollapsingHeader($"Zones ({Zones.Count})###{Id}z", TreeNodeFlags.DefaultOpen))
                return;

            if (Zones.Count == 0)
            {
                ImGui.Text("No EverQuest zones found. Set the EQ install path under Settings.");
                return;
            }

            ImGui.InputText($"Filter###{Id}zf", _filter, (uint)_filter.Length, InputTextFlags.Default, null);
            var filter = Read(_filter).Trim();

            ImGui.BeginChild($"zonelist###{Id}zl", new Vector2(0, 260), true, WindowFlags.Default);
            foreach (var name in Zones)
                if (name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 && ImGui.Selectable(name))
                    BeginLoad(name);
            ImGui.EndChild();
        }

        private int _scrollToSettings;

        void RenderSettingsSection()
        {
            if (_controller.OpenSettingsInMenu)
            {
                ImGui.SetNextTreeNodeOpen(true);
                _scrollToSettings = 5;
            }
            _controller.OpenSettingsInMenu = false;
            // Some frames in a row: the window can't scroll further than what it held a frame ago.
            if (_scrollToSettings > 0)
            {
                _scrollToSettings--;
                ImGui.SetScrollHere(0f);
            }
            if (!ImGui.CollapsingHeader($"Settings###{Id}s", Zones.Count == 0 ? TreeNodeFlags.DefaultOpen : 0))
                return;

            ImGui.Text("EQ install path (zones and models are read from here):");
            ImGui.InputText($"###{Id}sp", _eqPath, (uint)_eqPath.Length, InputTextFlags.Default, null);

            if (ImGui.Button($"Save EQ Path###{Id}ss", new Vector2(160, 28)))
            {
                _controller.Settings.EqInstallPath = Read(_eqPath).Trim();
                SettingsManager.Save(_controller.Settings);
                _controller.OpenClient();
                _statusOk = Zones.Count > 0;
                _status   = _statusOk ? $"EQ path saved: {Zones.Count} zones." : "No EverQuest zones in that folder.";
            }

            ImGui.Text("Server quests folder (for quest grids; NPC paths use the maps folder next to it):");
            ImGui.InputText($"###{Id}qp", _questsPath, (uint)_questsPath.Length, InputTextFlags.Default, null);
            if (ImGui.Button($"Save Quests Path###{Id}qs", new Vector2(160, 28)))
            {
                _controller.Settings.QuestsPath = Read(_questsPath).Trim();
                SettingsManager.Save(_controller.Settings);
                _statusOk = System.IO.Directory.Exists(_controller.Settings.QuestsPath);
                _status   = _statusOk ? "Quests path saved." : "That quests folder doesn't exist.";
            }

            ImGui.Separator();
            ImGui.Text("Spawn state markers (vertical lines above spawns):");

            var s = _controller.Settings;
            bool sel = s.ShowSelectedMarker;
            bool dirty = s.ShowDirtyMarkers;
            bool ph = s.ShowPlaceholderMarkers;
            bool grids = s.ShowPathGrids;

            bool changed = false;
            if (ImGui.Checkbox($"Selected spawn (cyan)###{Id}sSel", ref sel))
            { s.ShowSelectedMarker = sel; changed = true; }
            if (ImGui.Checkbox($"Dirty spawns (orange)###{Id}sDirty", ref dirty))
            { s.ShowDirtyMarkers = dirty; changed = true; }
            if (ImGui.Checkbox($"Placeholder spawns (yellow)###{Id}sPh", ref ph))
            { s.ShowPlaceholderMarkers = ph; changed = true; }
            if (ImGui.Checkbox($"Path grid for selected spawn (amber)###{Id}sGrid", ref grids))
            { s.ShowPathGrids = grids; changed = true; }
            if (changed) SettingsManager.Save(s);

            ImGui.Separator();
            _dbForm.RenderInline();
        }

        void BeginLoad(string zoneName)
        {
            _status = "";
            _loadingZone = zoneName;
            _loadPhase = LoadPhase.PaintMessage;
            _loadProgress = 0f;
            _loadLabel = "Preparing...";
            _recoveryChecked = false;
            _recoveryModalActive = false;
            _recoveryBuffer = null;
        }

        void RenderLoadingDialog(Gui gui)
        {
            // Centered on the OS window; fixed-size, non-movable, non-resizable modal. The
            // dialog grows taller when the recovery buttons are showing.
            const float dlgW = 480f;
            var dlgH = _recoveryModalActive ? 240f : 150f;
            var pos = new Vector2((gui.Dimensions.X - dlgW) / 2, (gui.Dimensions.Y - dlgH) / 2);

            ImGui.SetNextWindowPos(pos, Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(dlgW, dlgH), Condition.Always);

            const WindowFlags flags = WindowFlags.NoTitleBar | WindowFlags.NoMove
                                    | WindowFlags.NoResize   | WindowFlags.NoCollapse
                                    | WindowFlags.NoSavedSettings | WindowFlags.NoBringToFrontOnFocus;

            ImGui.BeginWindow($"###{Id}Loading", flags);

            if (_recoveryModalActive)
                RenderRecoveryModal();
            else
            {
                ImGui.Text($"Loading zone '{_loadingZone}'");
                ImGui.Text(_loadLabel);
                ImGui.Separator();
                ImGui.ProgressBar(_loadProgress, new Vector2(0, 28), $"{(_loadProgress * 100):F0}%");
            }

            ImGui.EndWindow();
        }

        void RenderRecoveryModal()
        {
            var b = _recoveryBuffer;
            ImGui.Text($"Unsaved changes for zone '{_loadingZone}'");
            ImGui.Text("found from a previous session.");
            ImGui.Separator();
            ImGui.Text($"  {b.TotalPending} pending change(s)");
            if (b.GridEntries.Count > 0)
                ImGui.Text($"  {b.GridEntries.Count} pending grid edits");
            ImGui.Text($"  Last edit: {b.LastModifiedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            ImGui.Separator();

            var sz = new Vector2(130, 28);
            if (ImGui.Button($"Restore###{Id}rvR", sz))
                FinishRecoveryWith(applyRestore: true, discard: false, cancel: false);
            ImGui.SameLine();
            if (ImGui.Button($"Discard###{Id}rvD", sz))
                FinishRecoveryWith(applyRestore: false, discard: true, cancel: false);
            ImGui.SameLine();
            if (ImGui.Button($"Cancel###{Id}rvC", sz))
                FinishRecoveryWith(applyRestore: false, discard: false, cancel: true);
        }

        void FinishRecoveryWith(bool applyRestore, bool discard, bool cancel)
        {
            try
            {
                if (applyRestore)
                    _controller.ApplyPendingBuffer(_recoveryBuffer);
                else if (discard)
                    EditBufferManager.DeleteForZone(_recoveryBuffer.Zone);
                else if (cancel)
                {
                    _controller.ForgetNextZone();
                    _controller.ClearCurrentZone();
                    _loadPhase = LoadPhase.None;
                    _loadingZone = null;
                    _loadProgress = 0f;
                    _loadLabel = "";
                    _recoveryChecked = false;
                    _recoveryModalActive = false;
                    _recoveryBuffer = null;
                    return;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MainMenu] Recovery '{_loadingZone}' failed: {ex}");
            }

            _recoveryModalActive = false;
            _recoveryBuffer = null;
            _loadProgress = 1f;
            _loadPhase = LoadPhase.Done;
            _loadLabel = "Ready.";
        }

        // Runs one phase of the load per frame. The bar's % shown BEFORE this call is what
        // the user sees during the phase's blocking work (so the label describes what's
        // happening while the bar sits at that value).
        void AdvanceLoadPhase()
        {
            try
            {
                switch (_loadPhase)
                {
                    case LoadPhase.PaintMessage:
                        _loadPhase = LoadPhase.ClearScene;
                        _loadLabel = "Clearing previous scene...";
                        break;

                    case LoadPhase.ClearScene:
                        _controller.ClearCurrentZone();
                        _loadProgress = 0.10f;
                        _loadPhase = LoadPhase.LoadGeometry;
                        _loadLabel = "Loading zone geometry...";
                        break;

                    case LoadPhase.LoadGeometry:
                        _controller.LoadZone(_loadingZone);
                        _loadProgress = 0.55f;
                        _loadPhase = LoadPhase.LoadDefault;
                        _loadLabel = "Loading fallback character...";
                        break;

                    case LoadPhase.LoadDefault:
                        _controller.LoadDefaultCharacterForZone(_loadingZone);
                        // Restore the last-known camera pose for this zone if we've been
                        // here before this session; otherwise drop to the (0,0,1000)
                        // default so first-visit still looks down from above the map.
                        if (!_controller.TryRestoreCameraForZone(_loadingZone))
                            VisualEQ.Engine.Globals.Camera.Position = new Vector3(0, 0, 1000);
                        _loadProgress = 0.65f;
                        _loadPhase = LoadPhase.FetchSpawns;
                        _loadLabel = "Fetching spawns from database...";
                        break;

                    case LoadPhase.FetchSpawns:
                        if (_controller.BeginSpawnLoad(_loadingZone))
                        {
                            _loadProgress = 0.68f;
                            _loadPhase = LoadPhase.SpawnLoadChunk;
                            _loadLabel = _controller.SpawnLoadTotal > 0
                                ? $"Placing spawn 0 of {_controller.SpawnLoadTotal}..."
                                : "No spawns for this zone.";
                        }
                        else
                        {
                            // No DB or already loaded — skip straight to done.
                            _loadProgress = 1.0f;
                            _loadPhase = LoadPhase.Done;
                            _loadLabel = "Ready.";
                        }
                        break;

                    case LoadPhase.SpawnLoadChunk:
                        _controller.ContinueSpawnLoad(SpawnLoadChunkSize);
                        if (_controller.SpawnLoadDone)
                        {
                            _loadProgress = 0.98f;
                            _loadPhase = LoadPhase.FinishSpawns;
                            _loadLabel = "Finalizing...";
                        }
                        else
                        {
                            // Progress sweeps 68% → 98% across the chunk phase.
                            float pct = _controller.SpawnLoadTotal == 0
                                ? 1f
                                : (float)_controller.SpawnLoadProcessed / _controller.SpawnLoadTotal;
                            _loadProgress = 0.68f + pct * 0.30f;
                            _loadLabel = $"Placing spawn {_controller.SpawnLoadProcessed} of {_controller.SpawnLoadTotal}...";
                        }
                        break;

                    case LoadPhase.FinishSpawns:
                        _controller.FinishSpawnLoad();
                        _loadProgress = 0.99f;
                        _loadPhase = LoadPhase.CheckRecovery;
                        _loadLabel = "Checking for unsaved changes...";
                        break;

                    case LoadPhase.CheckRecovery:
                        // First entry: query disk. Subsequent frames (while modal is up)
                        // do nothing here — the button handlers advance the state.
                        if (_recoveryModalActive) break;
                        if (!_recoveryChecked)
                        {
                            _recoveryChecked = true;
                            _recoveryBuffer = EditBufferManager.LoadForZone(_loadingZone);
                            if (_recoveryBuffer != null && !_recoveryBuffer.IsEmpty)
                            {
                                _recoveryModalActive = true;
                                _loadLabel = $"{_recoveryBuffer.TotalPending} pending edits from last session";
                                break;
                            }
                            _recoveryBuffer = null;
                        }
                        _loadProgress = 1f;
                        _loadPhase = LoadPhase.Done;
                        _loadLabel = "Ready.";
                        break;

                    case LoadPhase.Done:
                        _controller.ShowNextEnd();
                        _loadPhase = LoadPhase.None;
                        _loadingZone = null;
                        _loadProgress = 0f;
                        _loadLabel = "";
                        break;
                }
            }
            catch (Exception ex)
            {
                _controller.ForgetNextZone();
                _status   = $"Load failed: {ex.Message}";
                _statusOk = false;
                Console.WriteLine($"[MainMenu] Load '{_loadingZone}' failed at {_loadPhase}: {ex}");
                _loadPhase = LoadPhase.None;
                _loadingZone = null;
                _loadProgress = 0f;
                _loadLabel = "";
            }
        }

        static void Write(byte[] buf, string value)
        {
            Array.Clear(buf, 0, buf.Length);
            var bytes = Encoding.UTF8.GetBytes(value ?? "");
            Array.Copy(bytes, buf, Math.Min(bytes.Length, buf.Length - 1));
        }

        static string Read(byte[] buf) => Encoding.UTF8.GetString(buf).TrimEnd('\0');
    }
}
