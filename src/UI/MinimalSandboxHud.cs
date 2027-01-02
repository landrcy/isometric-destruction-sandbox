using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using DestructionSandbox.Tools;
using Godot;

namespace DestructionSandbox.UI;

/// <summary>
/// Ultra-minimal Houdini / ABRISS architectural HUD exposing ONLY the 4 locked controls:
///   1. Bottom-Center Floating Glass Dock (Build / Prebuilts / Props / Tools)
///   2. Top-Right Interactive Wind Compass Dial + Calm / Breeze / Gale pills
///   3. Bottom-Right Slow-Mo Pill (0.25x/1.0x) + F1 Customizer + ? Hotkeys + Utilities Popover
///   4. Top-Center Dynamic Reverse-Progress Rewind Bar (Hold Ctrl+Z) & Auto-Fading Toasts
/// Also routes silent power hotkeys (V, H, F1, F5, F9, Space, G, Hold Ctrl+Z).
/// </summary>
public partial class MinimalSandboxHud : CanvasLayer
{
    private const float DrawerShiftWidth = 406f;
    private const float EdgeMargin = 16f;
    private const float MaxRewindSeconds = 15.0f;

    private static readonly (string Id, string ShortLabel)[] OrderedPieces =
    [
        ("wall", "Wall"),
        ("window_wall", "Window"),
        ("curtain_wall", "Curtain"),
        ("door_wall", "Door"),
        ("pillar", "Pillar"),
        ("floor_slab", "Floor"),
        ("road_deck", "Road"),
        ("beam", "Beam"),
        ("sloped_roof", "Roof"),
        ("stairs", "Stairs"),
        ("support_brace", "Brace"),
        ("truss_span", "Truss"),
        ("rooftop_hvac", "HVAC")
    ];

    private Control _root = null!;

    // 1. Bottom-Center Dock
    private VBoxContainer _bottomCenterAnchor = null!;
    private PanelContainer _dockPanel = null!;
    private readonly Dictionary<SandboxMode, Button> _modeButtons = new();
    private HBoxContainer _buildMetaStrip = null!;
    private Control _buildRow = null!;
    private Control _prebuiltsRow = null!;
    private Control _propsRow = null!;
    private Control _toolsRow = null!;

    private readonly Dictionary<string, Button> _pieceButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PlaceableItemKind, Button> _placeItemButtons = new();
    private Button _placeDynamicBtn = null!;
    private Button _placeWeldBtn = null!;
    private HBoxContainer _materialSwatchContainer = null!;
    private readonly Dictionary<string, Button> _materialButtons = new(StringComparer.OrdinalIgnoreCase);
    private Button _rotateButton = null!;
    private Button _sliceLabelButton = null!;

    private HBoxContainer _blueprintListContainer = null!;
    private readonly Dictionary<string, Button> _blueprintButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _blueprintPaths = new(StringComparer.OrdinalIgnoreCase);
    private PanelContainer _saveBpPopover = null!;
    private LineEdit _saveBpNameInput = null!;
    private PanelContainer _arenaPopover = null!;
    private LineEdit _saveArenaNameInput = null!;
    private VBoxContainer _arenaListContainer = null!;

    private HBoxContainer _propsContainer = null!;
    private readonly Dictionary<string, Button> _propButtons = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<ToolKind, Button> _toolButtons = new();
    private Button _detonateInlineBtn = null!;
    private Button _detonateHeaderBtn = null!;
    private HBoxContainer _anvilTierGroup = null!;
    private Button[] _anvilTierButtons = Array.Empty<Button>();
    private HBoxContainer _waterModeGroup = null!;
    private Button[] _waterModeButtons = Array.Empty<Button>();
    private HBoxContainer _c4CountGroup = null!;
    private Button _c4CountBadge = null!;
    private HBoxContainer _sculptOptionsGroup = null!;
    private Button _sculptModeBtn = null!;
    private Button[] _sculptSizeButtons = Array.Empty<Button>();
    private Control _buildPlaceExtraControls = null!;

    // 2. Top-Right Wind Dial
    private PanelContainer _windCard = null!;
    private WindCompassDial _windDial = null!;
    private Label _windReadoutLabel = null!;
    private Button _windCalmBtn = null!;
    private Button _windBreezeBtn = null!;
    private Button _windGaleBtn = null!;

    // 3. Bottom-Right Slow-Mo Pill & Popovers
    private VBoxContainer _bottomRightAnchor = null!;
    private PanelContainer _bottomRightPillPanel = null!;
    private Button _pauseBtn = null!;
    private Button _stepFrameBtn = null!;
    private readonly List<(float Scale, Button Btn)> _speedButtons = new();
    private Button _customizerBtn = null!;
    private Button _helpBtn = null!;
    private Button _utilityBtn = null!;
    private PanelContainer _helpPopover = null!;
    private PanelContainer _utilityPopover = null!;

    // 4. Top-Center Rewind Bar, Freeze Time Banner & Status Toast
    private VBoxContainer _topCenterAnchor = null!;
    private PanelContainer _freezeBannerPanel = null!;
    private PanelContainer _rewindBarPanel = null!;
    private Label _rewindTimeLabel = null!;
    private ProgressBar _rewindProgressBar = null!;
    private PanelContainer _toastPanel = null!;
    private Label _toastLabel = null!;
    private float _toastTimer;
    private float _toastDuration;
    private bool _toastActive;

    // 4b. Live Vehicle Driving Controls & Tooltips Banner (auto-shown when entering any car/truck!)
    private PanelContainer _vehicleTooltipPanel = null!;
    private Label _vehicleHeaderLabel = null!;
    private Label _vehicleCamBadgeLabel = null!;
    private Label _vehicleHintsLabel = null!;

    // 5. Top-Left Cinema Mood, Lens, Stress X-Ray & 4-Map Switcher Strip
    private PanelContainer _cinemaStripCard = null!;
    private readonly Dictionary<LightingPresetKind, Button> _lightingButtons = new();
    private readonly Dictionary<CameraLensMode, Button> _lensButtons = new();
    private Button _stressViewBtn = null!;
    private Button? _muteAudioBtn;
    private readonly Dictionary<DestructionSandbox.Voxel.SandboxMapKind, Button> _mapButtons = new();

    // Runtime sync & ToolController loose binding
    private bool _rewindKeyHeld;
    private float _drawerShiftT;
    private float _startupElapsedSec;
    private ulong _lastWallUsec;
    private Vector2 _lastViewportSize = Vector2.Zero;
    private bool _layoutDeferredQueued;
    private int _lastBuildRot = -1;
    private int _lastSliceLayer = int.MinValue;
    private string _lastMaterialId = "";
    private string _lastPieceId = "";
    private int _lastAnvilTierIndex = -1;
    private int _lastArmedC4Count = -1;
    private int _lastC4OnlyCount = -1;
    private float _c4PollAccum;

    private Node? _toolControllerNode;
    private PropertyInfo? _armedC4Prop;
    private MethodInfo? _detonateMethod;
    private MethodInfo? _clearToolStateMethod;

    private SandboxServices? Services => SandboxServices.Instance;

    public override void _Ready()
    {
        Layer = 10;
        ProcessMode = ProcessModeEnum.Always;
        _lastWallUsec = Time.GetTicksUsec();

        BuildHudTree();

        var svc = Services;
        if (svc != null)
        {
            svc.ModeChanged += OnModeChanged;
            svc.ToolChanged += OnToolChanged;
            svc.PlaceStateChanged += UpdatePlaceModeVisuals;
            svc.TimeScaleChanged += OnTimeScaleChanged;
            svc.StressOverlayChanged += OnStressOverlayChanged;
            svc.MapChanged += OnMapChanged;
            svc.HudVisibilityChanged += OnHudVisibilityChanged;
            svc.CustomizerVisibilityChanged += OnCustomizerVisibilityChanged;
            svc.CatalogChanged += OnCatalogChanged;
            svc.StatusToastRequested += OnStatusToastRequested;
            svc.LightingPresetChanged += OnLightingPresetChanged;
            svc.LensModeChanged += OnLensModeChanged;
            svc.VehicleDriveStateChanged += OnVehicleDriveStateChanged;

            _root.Visible = svc.HudVisible;
            _drawerShiftT = svc.CustomizerOpen ? 1f : 0f;
        }

        var vp = GetViewport();
        if (vp != null)
            vp.SizeChanged += ApplyResponsiveLayout;

        RebuildMaterialSwatches();
        RebuildBlueprintButtons();
        RebuildPropButtons();
        SyncAllHudState();
        ApplyResponsiveLayout();
        QueueResponsiveLayout();
    }

    public override void _ExitTree()
    {
        if (_rewindKeyHeld)
        {
            _rewindKeyHeld = false;
            Services?.TimeRewind?.SetRewindHeld(false);
        }

        var vp = GetViewport();
        if (vp != null)
            vp.SizeChanged -= ApplyResponsiveLayout;

        var svc = Services;
        if (svc != null)
        {
            svc.ModeChanged -= OnModeChanged;
            svc.ToolChanged -= OnToolChanged;
            svc.PlaceStateChanged -= UpdatePlaceModeVisuals;
            svc.TimeScaleChanged -= OnTimeScaleChanged;
            svc.StressOverlayChanged -= OnStressOverlayChanged;
            svc.MapChanged -= OnMapChanged;
            svc.HudVisibilityChanged -= OnHudVisibilityChanged;
            svc.CustomizerVisibilityChanged -= OnCustomizerVisibilityChanged;
            svc.CatalogChanged -= OnCatalogChanged;
            svc.StatusToastRequested -= OnStatusToastRequested;
            svc.LightingPresetChanged -= OnLightingPresetChanged;
            svc.LensModeChanged -= OnLensModeChanged;
            svc.VehicleDriveStateChanged -= OnVehicleDriveStateChanged;
        }
    }

    public override void _Process(double delta)
    {
        ulong nowUsec = Time.GetTicksUsec();
        float wallDt = _lastWallUsec > 0 ? (nowUsec - _lastWallUsec) * 1e-6f : 0f;
        _lastWallUsec = nowUsec;

        float dt = (float)delta;
        float fallbackDt = Engine.TimeScale > 0.01 ? dt / (float)Engine.TimeScale : dt;
        float unscaledDt = wallDt > 0.0001f ? wallDt : fallbackDt;
        unscaledDt = Mathf.Clamp(unscaledDt, 0.001f, 0.05f);
        _startupElapsedSec += unscaledDt;

        var svc = Services;
        if (svc == null) return;

        // Guard against stuck Ctrl+Z rewind if window loses focus or modifier releases first
        if (_rewindKeyHeld && (!Input.IsKeyPressed(Key.Z) || !(Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta))))
        {
            _rewindKeyHeld = false;
            svc.TimeRewind?.SetRewindHeld(false);
        }

        // Smoothly re-center dock & shift right-side controls when F1 customizer drawer opens or viewport resizes
        float targetShift = svc.CustomizerOpen ? 1f : 0f;
        bool layoutDirty = false;
        if (Mathf.Abs(_drawerShiftT - targetShift) > 0.0005f)
        {
            _drawerShiftT = Mathf.MoveToward(_drawerShiftT, targetShift, unscaledDt * 8.5f);
            layoutDirty = true;
        }

        Vector2 vpSize = GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (vpSize != _lastViewportSize)
        {
            _lastViewportSize = vpSize;
            layoutDirty = true;
        }

        if (layoutDirty)
            ApplyResponsiveLayout();

        // Dynamic Rewind Bar (visible ONLY while actively rewinding)
        bool rewinding = _rewindKeyHeld || (svc.TimeRewind?.IsRewinding ?? false);
        if (_rewindBarPanel.Visible != rewinding)
        {
            _rewindBarPanel.Visible = rewinding;
            QueueResponsiveLayout();
        }
        if (rewinding)
        {
            float secs = Math.Clamp(svc.TimeRewind?.BufferedSeconds ?? 0f, 0f, MaxRewindSeconds);
            _rewindProgressBar.Value = secs;
            _rewindTimeLabel.Text = $"{secs.ToString("0.0", CultureInfo.InvariantCulture)}s / {MaxRewindSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";
        }

        // Auto-fading status toast
        UpdateToast(unscaledDt);

        // Keep lightweight HUD readouts synced with keyboard actions (R, 1..5, PgUp/Dn, RMB water)
        if (_lastBuildRot != svc.BuildRotY)
        {
            _lastBuildRot = svc.BuildRotY;
            int deg = (((_lastBuildRot % 4) + 4) % 4) * 90;
            _rotateButton.Text = $"R {deg}°";
        }

        int slice = svc.Camera?.ActiveSliceLayer ?? 999;
        if (_lastSliceLayer != slice)
        {
            _lastSliceLayer = slice;
            _sliceLabelButton.Text = slice >= 900 ? "Y: All" : $"Y: L{slice}";
        }

        if (!string.Equals(_lastMaterialId, svc.SelectedMaterialId, StringComparison.OrdinalIgnoreCase))
        {
            _lastMaterialId = svc.SelectedMaterialId;
            UpdateMaterialSelectionVisuals();
        }

        if (!string.Equals(_lastPieceId, svc.SelectedPieceId, StringComparison.OrdinalIgnoreCase))
        {
            _lastPieceId = svc.SelectedPieceId;
            UpdatePieceSelectionVisuals();
        }

        int anvilTier = ToolController.Instance?.Anvil?.SelectedTierIndex ?? AnvilTool.DefaultTierIndex;
        if (_lastAnvilTierIndex != anvilTier)
        {
            _lastAnvilTierIndex = anvilTier;
            UpdateAnvilTierVisuals();
        }

        if (svc.ActiveMode == SandboxMode.Tool && svc.ActiveTool == ToolKind.Sculpt)
        {
            UpdateSculptControlsVisuals();
        }

        // Poll placed explosive barrel / armed C4 charge counts at 10Hz via ToolController
        _c4PollAccum += unscaledDt;
        if (_c4PollAccum >= 0.10f)
        {
            _c4PollAccum = 0f;
            int armed = QueryArmedC4Count();
            int c4Only = ToolController.Instance?.C4?.ArmedCount ?? 0;
            if (armed != _lastArmedC4Count || c4Only != _lastC4OnlyCount)
            {
                _lastArmedC4Count = armed;
                _lastC4OnlyCount = c4Only;
                UpdateArmedC4Badges(armed);
            }
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey keyEvt) return;

        var svc = Services;
        if (svc == null) return;

        var focusOwner = GetViewport()?.GuiGetFocusOwner();
        bool typingInTextField = focusOwner is LineEdit or TextEdit;

        if (typingInTextField)
        {
            if (keyEvt.Pressed && !keyEvt.Echo && keyEvt.Keycode == Key.Escape)
            {
                focusOwner?.ReleaseFocus();
                GetViewport()?.SetInputAsHandled();
            }
            return;
        }

        // Hold Ctrl+Z -> continuous 15s time rewind
        if (keyEvt.Keycode == Key.Z && (keyEvt.CtrlPressed || keyEvt.MetaPressed))
        {
            if (keyEvt.Pressed && !keyEvt.Echo)
            {
                _rewindKeyHeld = true;
                svc.TimeRewind?.SetRewindHeld(true);
                GetViewport()?.SetInputAsHandled();
            }
            else if (!keyEvt.Pressed && _rewindKeyHeld)
            {
                _rewindKeyHeld = false;
                svc.TimeRewind?.SetRewindHeld(false);
                GetViewport()?.SetInputAsHandled();
            }
            return;
        }

        if (!keyEvt.Pressed && _rewindKeyHeld && (keyEvt.Keycode == Key.Z || keyEvt.Keycode == Key.Ctrl || keyEvt.Keycode == Key.Meta))
        {
            _rewindKeyHeld = false;
            svc.TimeRewind?.SetRewindHeld(false);
            return;
        }

        if (!keyEvt.Pressed || keyEvt.Echo) return;

        bool noMods = !keyEvt.CtrlPressed && !keyEvt.AltPressed && !keyEvt.MetaPressed;

        if (keyEvt.Keycode == Key.Escape)
        {
            if (svc.IsDrivingVehicle)
            {
                DestructionSandbox.Tools.ToolController.Instance?.Interact?.ExitVehicle(showToast: true);
                GetViewport()?.SetInputAsHandled();
                return;
            }
            if (CloseAllPopovers())
            {
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }

        if (keyEvt.IsActionPressed("toggle_customizer") || keyEvt.Keycode == Key.F1)
        {
            svc.ToggleCustomizer();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.IsActionPressed("quick_save") || keyEvt.Keycode == Key.F5)
        {
            svc.QuickSaveSnapshot();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.IsActionPressed("quick_load") || keyEvt.Keycode == Key.F9)
        {
            svc.QuickLoadSnapshot();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (!noMods) return;

        if (keyEvt.IsActionPressed("toggle_stress") || keyEvt.Keycode == Key.V)
        {
            svc.ToggleStressOverlay();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.IsActionPressed("toggle_hud") || keyEvt.Keycode == Key.H)
        {
            svc.ToggleHudVisible();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.Keycode == Key.F2 && svc.Audio != null)
        {
            bool muted = svc.Audio.ToggleMuted();
            if (_muteAudioBtn != null)
            {
                _muteAudioBtn.Text = muted ? "Muted" : "SFX";
                _muteAudioBtn.SetPressedNoSignal(muted);
            }
            ShowToast(muted ? "Audio Muted (F2)" : "Audio Unmuted (F2)");
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.Keycode == Key.Space || keyEvt.Keycode == Key.P)
        {
            if (keyEvt.Keycode == Key.Space && svc.IsDrivingVehicle)
                return; // Space acts as Handbrake while driving a car/truck!
            svc.TogglePause();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.IsActionPressed("toggle_slowmo"))
        {
            svc.ToggleSlowMo();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.Keycode == Key.Period)
        {
            svc.StepSingleFrame();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.Keycode == Key.Bracketleft)
        {
            svc.CycleSlowMoSpeed(-1);
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.Keycode == Key.Bracketright)
        {
            svc.CycleSlowMoSpeed(+1);
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (keyEvt.IsActionPressed("detonate_c4") || keyEvt.Keycode == Key.G)
        {
            TriggerDetonateC4();
            GetViewport()?.SetInputAsHandled();
        }
    }

    // ------------------------------------------------------------------------
    // Procedural HUD Construction (4 Locked Architectural Controls)
    // ------------------------------------------------------------------------
    private void BuildHudTree()
    {
        _root = new Control
        {
            Name = "MinimalHudRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Theme = UiThemeFactory.GetOrCreateStudioTheme()
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        BuildTopLeftCinemaStrip();
        BuildTopCenterIndicators();
        BuildTopRightWindDial();
        BuildBottomCenterDock();
        BuildBottomRightSlowMoControls();
    }

    // --- Top-Left Compact Cinema Mood & Camera Lens Strip ---
    private void BuildTopLeftCinemaStrip()
    {
        _cinemaStripCard = new PanelContainer
        {
            Name = "CinemaMoodLensStrip",
            MouseFilter = Control.MouseFilterEnum.Stop,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = EdgeMargin,
            OffsetTop = EdgeMargin
        };
        var stripStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDark, 12, 8, 6, withShadow: true);
        stripStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _cinemaStripCard.AddThemeStyleboxOverride("panel", stripStyle);
        _root.AddChild(_cinemaStripCard);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);

        (LightingPresetKind Preset, string Label, string Tip)[] moods =
        [
            (LightingPresetKind.DaylightPhotoStudio, "Daylight", "Daylight Photo Studio lighting (AgX)"),
            (LightingPresetKind.GoldenHourCinematic, "Golden", "Golden Hour Cinematic sun & warm sky"),
            (LightingPresetKind.DarkHolodeck, "Holodeck", "Dark Holodeck — vivid cyan hologram frontier")
        ];
        foreach (var (preset, label, tip) in moods)
        {
            var p = preset;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 8, 4);
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.ApplyLightingPreset(p);
                Services.Audio?.PlayUiClick(1.10f);
                SyncCinemaStripVisuals();
            };
            _lightingButtons[p] = btn;
            row.AddChild(btn);
        }

        row.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

        (CameraLensMode Mode, string Label, string Tip)[] lenses =
        [
            (CameraLensMode.TelephotoIsometric, "Tele 16°", "Telephoto Isometric lens (16° FOV cinema depth)"),
            (CameraLensMode.TrueOrthographic, "Ortho", "True Orthographic architectural lens")
        ];
        foreach (var (mode, label, tip) in lenses)
        {
            var m = mode;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 8, 4);
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.SetCameraLensMode(m);
                Services.Audio?.PlayUiClick(1.06f);
                SyncCinemaStripVisuals();
            };
            _lensButtons[m] = btn;
            row.AddChild(btn);
        }

        row.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

        _stressViewBtn = UiThemeFactory.CreatePillButton("Stress (V)", true, "Toggle Live Structural Stress & Weak-Point X-Ray Heatmap (V)", 11, 8, 4);
        _stressViewBtn.Pressed += () =>
        {
            Services?.ToggleStressOverlay();
            Services?.Audio?.PlayUiClick(1.12f);
        };
        row.AddChild(_stressViewBtn);

        // Compact second row directly below: 4 Breakable Preset Maps switcher
        var mapRow = new HBoxContainer();
        mapRow.AddThemeConstantOverride("separation", 4);

        var mapLbl = new Label { Text = "MAP" };
        mapLbl.AddThemeFontSizeOverride("font_size", 10);
        mapLbl.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        mapRow.AddChild(mapLbl);

        (DestructionSandbox.Voxel.SandboxMapKind Kind, string Label, string Tip)[] maps =
        [
            (DestructionSandbox.Voxel.SandboxMapKind.StudioCity, "City", "Studio City — Cabin, Brick Warehouse, Steel Bridge & 4-Story Office Tower"),
            (DestructionSandbox.Voxel.SandboxMapKind.ForestValley, "Forest", "Forest Valley — 100% Breakable Grass & Dirt Terrain, 14 Pine/Oak Trees, Barn, Cabin & Watchtower"),
            (DestructionSandbox.Voxel.SandboxMapKind.GlassSkyscraper, "Tower", "Glass Skyscraper — 6-Story Curtain-Wall Tower with Cantilevered Sky-Balconies"),
            (DestructionSandbox.Voxel.SandboxMapKind.StoneCastle, "Castle", "Stone Castle — Medieval Stone Fortress on Grassy Plateau with 4 Corner Towers & Keep")
        ];

        foreach (var (kind, label, tip) in maps)
        {
            var k = kind;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 9, 4);
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.LoadPresetMap(k);
                SyncCinemaStripVisuals();
            };
            _mapButtons[k] = btn;
            mapRow.AddChild(btn);
        }

        var outerCol = new VBoxContainer();
        outerCol.AddThemeConstantOverride("separation", 5);
        outerCol.AddChild(row);
        outerCol.AddChild(mapRow);
        _cinemaStripCard.AddChild(outerCol);
    }

    // --- 4. Top-Center Dynamic Rewind Bar & Auto-Fading Toasts ---
    private void BuildTopCenterIndicators()
    {
        _topCenterAnchor = new VBoxContainer
        {
            Name = "TopCenterIndicators",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            GrowHorizontal = Control.GrowDirection.Both,
            GrowVertical = Control.GrowDirection.End,
            OffsetTop = EdgeMargin,
            OffsetBottom = EdgeMargin,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            Alignment = BoxContainer.AlignmentMode.Begin
        };
        _topCenterAnchor.AddThemeConstantOverride("separation", 8);
        _root.AddChild(_topCenterAnchor);

        // Icy-Cyan Freeze Time Banner (visible only while time is frozen via Space / P / Freeze button)
        _freezeBannerPanel = new PanelContainer
        {
            Name = "FreezeTimeBanner",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var freezeStyle = UiThemeFactory.CreateGlassPanelStyle(new Color(0.05f, 0.12f, 0.18f, 0.92f), 14, 16, 6, withShadow: true);
        freezeStyle.BorderColor = new Color(0.32f, 0.88f, 1.0f, 0.92f);
        freezeStyle.BorderWidthLeft = 2;
        freezeStyle.BorderWidthRight = 2;
        freezeStyle.BorderWidthTop = 2;
        freezeStyle.BorderWidthBottom = 2;
        _freezeBannerPanel.AddThemeStyleboxOverride("panel", freezeStyle);

        var freezeLbl = new Label
        {
            Text = "❄  TIME FROZEN  ·  ORBIT / PLACE / WELD / SCULPT FREELY  ·  SPACE / P TO RESUME",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        freezeLbl.AddThemeFontSizeOverride("font_size", 11);
        freezeLbl.AddThemeColorOverride("font_color", new Color(0.68f, 0.96f, 1.0f, 1.0f));
        _freezeBannerPanel.AddChild(freezeLbl);
        _topCenterAnchor.AddChild(_freezeBannerPanel);

        // Reverse-Progress Rewind Bar (hidden unless holding Ctrl+Z)
        _rewindBarPanel = new PanelContainer
        {
            Name = "RewindBar",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(304f, 0f),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var rewStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDarkElevated, 10, 14, 8, withShadow: true);
        rewStyle.BorderColor = new Color(UiThemeFactory.AccentAmber.R, UiThemeFactory.AccentAmber.G, UiThemeFactory.AccentAmber.B, 0.55f);
        _rewindBarPanel.AddThemeStyleboxOverride("panel", rewStyle);

        var rewBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rewBox.AddThemeConstantOverride("separation", 5);

        var rewHdr = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        var rewTitle = new Label
        {
            Text = "«  REWINDING  [Ctrl+Z]",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        rewTitle.AddThemeFontSizeOverride("font_size", 11);
        rewTitle.AddThemeColorOverride("font_color", UiThemeFactory.AccentAmber);

        _rewindTimeLabel = new Label
        {
            Text = "15.0s / 15.0s",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _rewindTimeLabel.AddThemeFontSizeOverride("font_size", 11);
        _rewindTimeLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

        rewHdr.AddChild(rewTitle);
        rewHdr.AddChild(_rewindTimeLabel);
        rewBox.AddChild(rewHdr);

        _rewindProgressBar = new ProgressBar
        {
            MinValue = 0.0,
            MaxValue = MaxRewindSeconds,
            Value = MaxRewindSeconds,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0f, 5f),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        rewBox.AddChild(_rewindProgressBar);
        _rewindBarPanel.AddChild(rewBox);
        _topCenterAnchor.AddChild(_rewindBarPanel);

        // Auto-Fading Status Toast Pill
        _toastPanel = new PanelContainer
        {
            Name = "StatusToast",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var toastStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassLight, 16, 16, 6, withShadow: true);
        toastStyle.BorderColor = UiThemeFactory.BorderDarkHairline;
        toastStyle.ShadowSize = 10;
        _toastPanel.AddThemeStyleboxOverride("panel", toastStyle);

        _toastLabel = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _toastLabel.AddThemeFontSizeOverride("font_size", 12);
        _toastLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkDark);
        _toastPanel.AddChild(_toastLabel);
        _topCenterAnchor.AddChild(_toastPanel);
    }

    // --- 2. Top-Right Compact Wind Dial ---
    private void BuildTopRightWindDial()
    {
        _windCard = new PanelContainer
        {
            Name = "WindDialCard",
            MouseFilter = Control.MouseFilterEnum.Stop,
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            GrowHorizontal = Control.GrowDirection.Begin,
            GrowVertical = Control.GrowDirection.End,
            OffsetTop = EdgeMargin,
            OffsetBottom = EdgeMargin
        };
        var cardStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDark, 12, 10, 8, withShadow: true);
        _windCard.AddThemeStyleboxOverride("panel", cardStyle);
        _root.AddChild(_windCard);

        var vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
        vbox.AddThemeConstantOverride("separation", 5);
        _windCard.AddChild(vbox);

        var hdrRow = new HBoxContainer();
        var title = new Label { Text = "WIND", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        title.AddThemeFontSizeOverride("font_size", 10);
        title.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);

        _windReadoutLabel = new Label { Text = "32° · 5.5m/s", HorizontalAlignment = HorizontalAlignment.Right };
        _windReadoutLabel.AddThemeFontSizeOverride("font_size", 10);
        _windReadoutLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

        hdrRow.AddChild(title);
        hdrRow.AddChild(_windReadoutLabel);
        vbox.AddChild(hdrRow);

        _windDial = new WindCompassDial
        {
            CustomMinimumSize = new Vector2(96f, 96f),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            TooltipText = "Click or drag compass to steer live wind direction (0–360°)"
        };
        _windDial.DirectionSteered += deg =>
        {
            if (Services == null) return;
            Services.Catalog.Atmosphere.WindDirectionDeg = deg;
            Services.NotifyCatalogEdited();
            PushImmediateWindIndicator();
            SyncWindVisuals();
        };
        vbox.AddChild(_windDial);

        var pillRow = new HBoxContainer();
        pillRow.AddThemeConstantOverride("separation", 3);

        _windCalmBtn = UiThemeFactory.CreatePillButton("Calm", true, "Calm breeze (1.5 m/s)", 10, 6, 3);
        _windBreezeBtn = UiThemeFactory.CreatePillButton("Breeze", true, "Steady breeze (6.0 m/s)", 10, 6, 3);
        _windGaleBtn = UiThemeFactory.CreatePillButton("Gale", true, "Strong gale (16.0 m/s)", 10, 6, 3);

        _windCalmBtn.Pressed += () => ApplyWindPreset(1.5f, 0.5f, "Wind: Calm");
        _windBreezeBtn.Pressed += () => ApplyWindPreset(6.0f, 2.0f, "Wind: Breeze");
        _windGaleBtn.Pressed += () => ApplyWindPreset(16.0f, 5.5f, "Wind: Gale");

        pillRow.AddChild(_windCalmBtn);
        pillRow.AddChild(_windBreezeBtn);
        pillRow.AddChild(_windGaleBtn);
        vbox.AddChild(pillRow);
    }

    // --- 1. Bottom-Center Floating Glass Dock ---
    private void BuildBottomCenterDock()
    {
        _bottomCenterAnchor = new VBoxContainer
        {
            Name = "BottomCenterDockAnchor",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowHorizontal = Control.GrowDirection.Both,
            GrowVertical = Control.GrowDirection.Begin,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            OffsetTop = -EdgeMargin,
            OffsetBottom = -EdgeMargin,
            Alignment = BoxContainer.AlignmentMode.End
        };
        _bottomCenterAnchor.AddThemeConstantOverride("separation", 8);
        _root.AddChild(_bottomCenterAnchor);

        BuildPrebuiltPopovers();
        BuildVehicleDriveTooltipPanel();

        _dockPanel = new PanelContainer
        {
            Name = "MainDockPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var dockStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDark, 12, 10, 8, withShadow: true);
        dockStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _dockPanel.AddThemeStyleboxOverride("panel", dockStyle);
        _bottomCenterAnchor.AddChild(_dockPanel);

        var dockVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
        dockVBox.AddThemeConstantOverride("separation", 7);
        _dockPanel.AddChild(dockVBox);

        // Top Mode Tab Strip
        var modeRow = new HBoxContainer();
        modeRow.AddThemeConstantOverride("separation", 4);

        (SandboxMode Mode, string Label, string Tip)[] modes =
        [
            (SandboxMode.Build, "Place", "Place Mode: place 100% voxel blocks, walls, ramps, houses, cars & props, and Weld stuff together!"),
            (SandboxMode.PrebuiltStamp, "Prebuilts", "Stamp starter or custom JSON blueprints & manage arenas"),
            (SandboxMode.PropPlace, "Props", "Place explosive barrels, fuel tanks, and drop-weights"),
            (SandboxMode.Tool, "Tools", "Focused voxel demolition weapons & physics tools")
        ];

        foreach (var (mode, label, tip) in modes)
        {
            var m = mode;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 11, 4);
            btn.Pressed += () =>
            {
                ClosePrebuiltPopovers();
                if (m == SandboxMode.PrebuiltStamp)
                {
                    RebuildBlueprintButtons();
                    SelectAndPreviewCurrentBlueprint();
                }
                Services?.SetMode(m);
            };
            _modeButtons[m] = btn;
            modeRow.AddChild(btn);
        }

        // Right-aligned Place Mode context controls (Materials + Static/Dynamic + Rotate + Y-Slice)
        var spacer = new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(10f, 0f),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        modeRow.AddChild(spacer);

        _buildMetaStrip = new HBoxContainer();
        _buildMetaStrip.AddThemeConstantOverride("separation", 4);

        // Color-coded PBR Material Swatches (dynamic from Catalog.Materials — shown in Place Mode AND Sculpt Tool!)
        _materialSwatchContainer = new HBoxContainer();
        _materialSwatchContainer.AddThemeConstantOverride("separation", 3);
        _buildMetaStrip.AddChild(_materialSwatchContainer);

        var placeExtras = new HBoxContainer();
        placeExtras.AddThemeConstantOverride("separation", 4);
        _buildPlaceExtraControls = placeExtras;
        placeExtras.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

        // Static vs Dynamic toggle for Place Mode voxel blocks/beams/walls!
        _placeDynamicBtn = UiThemeFactory.CreatePillButton("Static", true, "Toggle placing blocks as Static structures vs Dynamic physics pieces (great for welding onto cars!)", 11, 8, 4);
        _placeDynamicBtn.Pressed += () =>
        {
            if (Services == null) return;
            Services.SetPlaceAsDynamic(!Services.PlaceAsDynamic);
            Services.Audio?.PlayUiClick(Services.PlaceAsDynamic ? 1.15f : 0.96f);
        };
        placeExtras.AddChild(_placeDynamicBtn);

        // Rotate R button
        _rotateButton = UiThemeFactory.CreatePillButton("R 0°", false, "Rotate piece 90° clockwise (R)", 11, 7, 4);
        _rotateButton.Pressed += () =>
        {
            if (Services == null) return;
            Services.BuildRotY = (Services.BuildRotY + 1) % 4;
            Services.Audio?.PlayUiClick(1.1f);
        };
        placeExtras.AddChild(_rotateButton);

        // Y-Slice Indicator (- / Y: All / +)
        var sliceDown = UiThemeFactory.CreatePillButton("−", false, "Lower Y-Slice Cutaway (PageDown / Shift+Scroll)", 11, 6, 4);
        sliceDown.Pressed += () => StepSliceLayer(-1);

        _sliceLabelButton = UiThemeFactory.CreatePillButton("Y: All", false, "Click to toggle Y-Layer Cutaway (PageUp/PageDown)", 11, 7, 4);
        _sliceLabelButton.Pressed += ToggleSliceMode;

        var sliceUp = UiThemeFactory.CreatePillButton("+", false, "Raise Y-Slice Cutaway (PageUp / Shift+Scroll)", 11, 6, 4);
        sliceUp.Pressed += () => StepSliceLayer(+1);

        placeExtras.AddChild(sliceDown);
        placeExtras.AddChild(_sliceLabelButton);
        placeExtras.AddChild(sliceUp);
        _buildMetaStrip.AddChild(placeExtras);
        modeRow.AddChild(_buildMetaStrip);

        _detonateHeaderBtn = UiThemeFactory.CreatePillButton("Detonate (G)", false, "Detonate all placed explosive barrels (G)", 11, 10, 4);
        UiThemeFactory.ApplyAccentButtonStyle(
            _detonateHeaderBtn,
            UiThemeFactory.AccentVermilion,
            UiThemeFactory.AccentVermilionHover,
            Colors.White,
            6, 10, 4);
        _detonateHeaderBtn.Visible = false;
        _detonateHeaderBtn.Pressed += TriggerDetonateC4;
        modeRow.AddChild(_detonateHeaderBtn);

        dockVBox.AddChild(modeRow);
        dockVBox.AddChild(new HSeparator());

        // Mode Sub-Rows
        _buildRow = BuildBuildRow();
        _prebuiltsRow = BuildPrebuiltsRow();
        _propsRow = BuildPropsRow();
        _toolsRow = BuildToolsRow();

        dockVBox.AddChild(_buildRow);
        dockVBox.AddChild(_prebuiltsRow);
        dockVBox.AddChild(_propsRow);
        dockVBox.AddChild(_toolsRow);
    }

    private Control BuildBuildRow()
    {
        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 3);

        (PlaceableItemKind Kind, string Label, string Tip, Color Swatch)[] items =
        [
            (PlaceableItemKind.Cube,            "Cube",    "1×1×1m solid voxel cube (LMB place · RMB erase · R rotate)", new Color(0.64f, 0.72f, 0.80f)),
            (PlaceableItemKind.Wall,            "Wall",    "3×2.5×0.5m voxel wall", new Color(0.76f, 0.44f, 0.34f)),
            (PlaceableItemKind.Pillar,          "Pillar",  "0.75×3m voxel support column", new Color(0.78f, 0.78f, 0.76f)),
            (PlaceableItemKind.Beam,            "Beam",    "3.5m voxel structural girder / battering ram (awesome welded to cars!)", new Color(0.46f, 0.54f, 0.64f)),
            (PlaceableItemKind.Slab,            "Slab",    "3×3m voxel floor / bridge deck", new Color(0.70f, 0.72f, 0.74f)),
            (PlaceableItemKind.Ramp,            "Ramp",    "3×1.5m drivable stepped voxel ramp", new Color(0.72f, 0.58f, 0.40f)),
            (PlaceableItemKind.MiniHouse,       "House",   "Breakable voxel mini-house with windows & doorway", new Color(0.84f, 0.54f, 0.36f)),
            (PlaceableItemKind.Sedan,           "Sedan",   "100% voxel Red Sport Sedan (drivable with Interact!)", new Color(0.88f, 0.22f, 0.24f)),
            (PlaceableItemKind.Pickup,          "Pickup",  "100% voxel Blue Pickup Truck (drivable with Interact!)", new Color(0.22f, 0.50f, 0.88f)),
            (PlaceableItemKind.FuelTanker,      "Tanker",  "100% voxel Fuel Tanker Semi-Truck", new Color(0.80f, 0.84f, 0.88f)),
            (PlaceableItemKind.ExplosiveBarrel, "Barrel",  "Voxel Explosive Barrel (weld onto cars or walls!)", UiThemeFactory.AccentVermilion),
            (PlaceableItemKind.SteelAnvil,      "Anvil",   "3.5-Ton Voxel Steel Anvil", new Color(0.46f, 0.50f, 0.56f)),
            (PlaceableItemKind.FuelTank,        "Fuel",    "Pressurized Voxel Fuel Tank", UiThemeFactory.AccentAmber)
        ];

        for (int i = 0; i < items.Length; i++)
        {
            if (i == 7 || i == 10)
                row.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

            var item = items[i];
            var k = item.Kind;
            var btn = UiThemeFactory.CreatePillButton(item.Label, true, item.Tip, 11, 6, 4);
            btn.Icon = UiThemeFactory.BuildSwatchTexture(item.Swatch, 8);
            btn.Pressed += () =>
            {
                Services?.SetPlaceItem(k, enterPlaceMode: true);
                Services?.Audio?.PlayUiClick(1.06f);
            };
            _placeItemButtons[k] = btn;
            row.AddChild(btn);
        }

        row.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

        // Rigid Weld Mode right inside Place Mode!
        _placeWeldBtn = UiThemeFactory.CreatePillButton(
            "Weld",
            true,
            "Click Object A -> Object B to rigidly weld stuff together! (Cars + Beams + Barrels + Static Voxel Bridges · RMB cuts weld)",
            11, 9, 4);
        _placeWeldBtn.Icon = UiThemeFactory.BuildSwatchTexture(new Color(1.0f, 0.66f, 0.14f, 1.0f), 8);
        _placeWeldBtn.Pressed += () =>
        {
            if (Services == null) return;
            Services.SetPlaceWeldSubMode(!Services.PlaceWeldSubMode, enterPlaceMode: true);
            Services.Audio?.PlayUiClick(1.18f);
        };
        row.AddChild(_placeWeldBtn);

        return row;
    }

    private Button CreatePieceDockButton(string pid, string shortLabel)
    {
        string tip = shortLabel;
        if (Services?.Catalog.Pieces.TryGetValue(pid, out var spec) == true)
        {
            tip = $"{spec.DisplayName} ({spec.SizeMeters[0].ToString("0.#", CultureInfo.InvariantCulture)}×{spec.SizeMeters[1].ToString("0.#", CultureInfo.InvariantCulture)}×{spec.SizeMeters[2].ToString("0.#", CultureInfo.InvariantCulture)}m)";
            if (spec.SupportBonus > 0f) tip += $" · +{spec.SupportBonus.ToString("0.##", CultureInfo.InvariantCulture)} Support";
            if (spec.SpanBonus > 0) tip += $" · +{spec.SpanBonus} Span";
            if (spec.HasGlassPane) tip += " · Glazed";
        }

        var btn = UiThemeFactory.CreatePillButton(shortLabel, true, tip, 11, 7, 4);
        btn.Pressed += () =>
        {
            if (Services == null) return;
            Services.SelectedPieceId = pid;
            Services.SetMode(SandboxMode.Build);
            UpdatePieceSelectionVisuals();
        };
        _pieceButtons[pid] = btn;
        return btn;
    }

    private Control BuildPrebuiltsRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);

        _blueprintListContainer = new HBoxContainer();
        _blueprintListContainer.AddThemeConstantOverride("separation", 4);
        row.AddChild(_blueprintListContainer);

        row.AddChild(UiThemeFactory.CreateHairlineVDivider(22f));

        var saveBpBtn = UiThemeFactory.CreatePillButton("Save Blueprint", false, "Normalize & save current structure to user://blueprints/", 11, 9, 5);
        saveBpBtn.Pressed += () =>
        {
            bool next = !_saveBpPopover.Visible;
            CloseAllPopovers();
            _saveBpPopover.Visible = next;
            if (next)
            {
                _saveBpNameInput.Text = $"custom_bp_{DateTime.Now:HHmmss}";
                _saveBpNameInput.GrabFocus();
                _saveBpNameInput.SelectAll();
            }
            QueueResponsiveLayout();
        };

        var arenasBtn = UiThemeFactory.CreatePillButton("Save / Load Arena", false, "Save or load full arena snapshots & F5/F9 quicksave", 11, 9, 5);
        arenasBtn.Pressed += () =>
        {
            bool next = !_arenaPopover.Visible;
            CloseAllPopovers();
            if (next) RebuildArenaList();
            _arenaPopover.Visible = next;
            QueueResponsiveLayout();
        };

        row.AddChild(saveBpBtn);
        row.AddChild(arenasBtn);
        return row;
    }

    private Control BuildPropsRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);

        _propsContainer = new HBoxContainer();
        _propsContainer.AddThemeConstantOverride("separation", 5);
        row.AddChild(_propsContainer);

        var hint = new Label { Text = "Click on slab or structure to place" };
        hint.AddThemeFontSizeOverride("font_size", 10);
        hint.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        hint.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));
        row.AddChild(hint);

        return row;
    }

    private Control BuildToolsRow()
    {
        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 4);

        var row1 = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row1.AddThemeConstantOverride("separation", 4);
        var row2 = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row2.AddThemeConstantOverride("separation", 4);
        var row3 = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row3.AddThemeConstantOverride("separation", 4);

        (ToolKind Tool, string Label, string Tip, Color Swatch, int RowIdx)[] tools =
        [
            (
                ToolKind.ExplosiveBarrel,
                "[1] Barrel",
                "Left-click to place physical explosive barrels · Right-click or G to detonate chain reactions",
                UiThemeFactory.AccentVermilion,
                0
            ),
            (
                ToolKind.SpawnFire,
                "[2] Fire",
                "Click or hold-drag to ignite voxels, spawn burning fuel puddles, and cook off barrels",
                UiThemeFactory.AccentAmber,
                0
            ),
            (
                ToolKind.MetalAnvil,
                "[3] Anvil",
                "Left-click to drop a heavy forged cast-iron anvil from overhead · R or Right-click cycles weight",
                new Color(0.54f, 0.59f, 0.65f, 1.0f),
                0
            ),
            (
                ToolKind.WaterTool,
                "[4] Water",
                "Left-click to spray Fire Hose or unleash Flood Dump (extinguishes fire into steam) · Right-click toggles Hose / Flood",
                new Color(0.24f, 0.78f, 0.96f, 1.0f),
                0
            ),
            (
                ToolKind.GodHand,
                "[5] God Hand",
                "Left-drag chunks/props to lift & slam (R/F height) · Hold-drag buildings to rip & carry · Right-click empty-handed for Telekinetic Shockwave Punch",
                new Color(0.14f, 0.85f, 0.96f, 1.0f),
                0
            ),
            (
                ToolKind.Dynamite,
                "[6] Dynamite",
                "Left-click to throw a bouncing dynamite stick (2s sparking fuse, strong compact explosion) · Right-click for gentle close lob",
                new Color(0.86f, 0.20f, 0.14f, 1.0f),
                0
            ),
            (
                ToolKind.AntimatterBomb,
                "[7] Antimatter",
                "Left-click to drop a WorldBox-style Antimatter Bomb (deletes everything in a black-violet vortex) · Right-click for instant singularity · R cycles radius",
                new Color(0.58f, 0.14f, 0.98f, 1.0f),
                0
            ),
            (
                ToolKind.RemoteC4,
                "[8] C4",
                "Left-click to attach C4 to any wall, floor, or object (2x stronger than TNT, up to 15 active) · Right-click or G to detonate · Also explodes on force or nearby blasts",
                new Color(0.62f, 0.72f, 0.30f, 1.0f),
                0
            ),
            (
                ToolKind.Molotov,
                "[9] Molotov",
                "Left-click to throw a flaming Molotov Cocktail (shatters on impact, splashes persistent burning fuel & drips down walls) · Right-click for close lob",
                new Color(1.00f, 0.44f, 0.08f, 1.0f),
                0
            ),
            (
                ToolKind.PlasmaSaw,
                "[0] Plasma",
                "Left-drag to slice clean superheated plasma kerfs through wood, brick, concrete, glass & steel · Right-drag for straight Laser Plane Slice · R toggles kerf width",
                new Color(0.10f, 0.92f, 1.00f, 1.0f),
                1
            ),
            (
                ToolKind.OrbitalIon,
                "[I] Ion",
                "Left-click to call a sky-to-ground Orbital Ion Cannon strike that vaporizes steel, concrete & skyscrapers · Right-drag to sweep beam",
                new Color(0.32f, 0.88f, 1.00f, 1.0f),
                1
            ),
            (
                ToolKind.CryoFreeze,
                "[C] Cryo",
                "Left-drag Cryo Freeze Laser straight to your mouse (like Plasma Saw, freezes whatever it hits into glass-brittle CryoIce) · Right-drag Freeze Line Sweep (or tap Cryo Bomb) · R toggles width",
                new Color(0.66f, 0.95f, 1.00f, 1.0f),
                1
            ),
            (
                ToolKind.GuidedMissile,
                "[M] Missile",
                "Left-click to launch a steerable Guided Cruise Missile · Right-click for 4× Stronger Heavy 3-Missile Carpet Airstrike salvo",
                new Color(1.00f, 0.38f, 0.14f, 1.0f),
                1
            ),
            (
                ToolKind.LaserBomb,
                "[L] Laser",
                "Left-click to throw Red Laser Bomb (2s charge -> stays still & fires 12 infinite-range blooming red Plasma-Saw lasers for 2s) · Right-click for Freeze Laser Bomb variant · R toggles throw/lob",
                new Color(1.00f, 0.16f, 0.14f, 1.0f),
                1
            ),
            (
                ToolKind.ShockwaveGrenade,
                "[K] Shock",
                "Left-click to throw timed Shockwave Grenade (1.6s fuse, zero smoke — blinding Gaussian flash & controlled outward push) · Right-click for close lob · R cycles fuse timer",
                new Color(0.84f, 0.96f, 1.00f, 1.0f),
                1
            ),
            (
                ToolKind.Nuke,
                "Nuke",
                "Left-click to drop Tactical Nuclear Warhead (blinding thermal flash, realistic boiling mushroom cloud, roof blow-offs & progressive decay-fade to dust!) · Right-click toggles Surface/Airburst",
                new Color(1.00f, 0.72f, 0.12f, 1.0f),
                1
            ),
            (
                ToolKind.Earthquake,
                "Quake",
                "Left-click to rip open a jagged voxel seismic ravine straight through the ground & buildings — holds open as debris falls in, then closes back & restores the ground · Right-click rotates fault angle",
                new Color(0.84f, 0.50f, 0.20f, 1.0f),
                1
            ),
            (
                ToolKind.GravityWell,
                "Gravity",
                "Left-click to deploy a Gravity Well (5.4s) · Right-click toggles LIFT (2× Anti-Gravity straight UP) vs CRUSH (3× Gravity straight DOWN)",
                new Color(0.20f, 0.92f, 0.96f, 1.0f),
                1
            ),
            (
                ToolKind.Sledgehammer,
                "Sledge",
                "Left-click (or hold) to swing a heavy 3D forged-steel Sledgehammer through brick, glass, wood & concrete · Right-click for Heavy Overhead Smash",
                new Color(0.76f, 0.78f, 0.84f, 1.0f),
                2
            ),
            (
                ToolKind.Interact,
                "Interact",
                "Left-click any car or truck (Sedan, Pickup, Fuel Tanker) to drive & climb over rubble! WASD move · SHIFT boost · SPACE brake · R 3rd-Person Follow Cam (F5) · Esc/RMB exit",
                new Color(0.18f, 0.90f, 0.56f, 1.0f),
                2
            ),
            (
                ToolKind.Rope,
                "Rope",
                "Click Point A then Point B to tie a multi-limb voxel rope (limb count scales with length) · Tethers cars, rubble & walls with real physics · RMB snips nearest · R cuts all",
                new Color(0.84f, 0.67f, 0.40f, 1.0f),
                2
            ),
            (
                ToolKind.Balloon,
                "Balloon",
                "Left-click to tie a bright solid-color voxel balloon that pulls upward! Right-click ties a 5-balloon bouquet (floats cars, barrels & rips chunks skyward) · R pops all",
                new Color(0.98f, 0.34f, 0.62f, 1.0f),
                2
            ),
            (
                ToolKind.Weld,
                "Weld",
                "Click Object A -> Object B to rigidly weld stuff together! Joins cars, beams, barrels, rubble & static voxel steel bridges · Right-click cuts nearest weld",
                new Color(1.0f, 0.66f, 0.14f, 1.0f),
                2
            ),
            (
                ToolKind.Thruster,
                "Thruster",
                "100% Voxel Rocket Thruster! LMB attach to any car, barrel, or block · RMB or T to ignite/cut roaring voxel flames & rocket-boost cars through walls!",
                new Color(1.0f, 0.36f, 0.10f, 1.0f),
                2
            ),
            (
                ToolKind.Motor,
                "Motor",
                "100% Voxel Spinning Motor / Axle! Click Base -> Click Rotor (or click twice on same surface to auto-mount a 3.5m spinning steel demolition blade!) · RMB/M reverses or stops",
                new Color(0.24f, 0.58f, 0.98f, 1.0f),
                2
            ),
            (
                ToolKind.Piston,
                "Piston",
                "100% Voxel Hydraulic Piston! LMB mount industrial yellow cylinder with telescoping chrome ram · RMB or X to fire/retract — punches walls & launches cars/barrels!",
                new Color(0.98f, 0.78f, 0.14f, 1.0f),
                2
            ),
            (
                ToolKind.Spring,
                "Spring",
                "100% Voxel Helical Bungee Spring! Click Point A -> Point B to stretch a 42-segment coiled voxel spring for real Hooke's Law slingshots & bungee drops · RMB snips",
                new Color(0.98f, 0.44f, 0.12f, 1.0f),
                2
            ),
            (
                ToolKind.Sculpt,
                "Sculpt",
                "Live Voxel Sculpting & Painting! LMB drag to Add or Paint micro-voxels (pick material above) · RMB drag to Carve clean tunnels/doorways · R toggles Add/Paint · B cycles brush size",
                new Color(0.68f, 0.42f, 0.98f, 1.0f),
                2
            )
        ];

        foreach (var (tool, label, tip, swatch, rowIdx) in tools)
        {
            var t = tool;
            var targetRow = rowIdx == 0 ? row1 : (rowIdx == 1 ? row2 : row3);
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 7, 4);
            btn.Icon = UiThemeFactory.BuildSwatchTexture(swatch, 8);
            btn.Pressed += () => Services?.SetTool(t);
            _toolButtons[t] = btn;
            targetRow.AddChild(btn);

            if (t == ToolKind.ExplosiveBarrel)
            {
                _detonateInlineBtn = UiThemeFactory.CreatePillButton("Detonate (G)", false, "Detonate placed explosives (G)", 10, 8, 4);
                UiThemeFactory.ApplyAccentButtonStyle(
                    _detonateInlineBtn,
                    UiThemeFactory.AccentVermilion,
                    UiThemeFactory.AccentVermilionHover,
                    Colors.White,
                    6, 8, 4);
                _detonateInlineBtn.Visible = false;
                _detonateInlineBtn.Pressed += TriggerDetonateC4;
                targetRow.AddChild(_detonateInlineBtn);
            }

            if (t == ToolKind.MetalAnvil)
            {
                _anvilTierGroup = new HBoxContainer { Visible = false };
                _anvilTierGroup.AddThemeConstantOverride("separation", 3);
                _anvilTierGroup.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

                (string PillLabel, string TierTip)[] tierPills =
                [
                    ("1.5t", "1,500 kg — Standard Cast-Iron Anvil"),
                    ("3.5t", "3,500 kg — Heavy Forged Anvil (Default)"),
                    ("8.0t", "8,000 kg — Mega Industrial Drop-Anvil")
                ];

                _anvilTierButtons = new Button[tierPills.Length];
                for (int i = 0; i < tierPills.Length; i++)
                {
                    int idx = i;
                    var tierBtn = UiThemeFactory.CreatePillButton(tierPills[i].PillLabel, true, tierPills[i].TierTip, 10, 7, 4);
                    tierBtn.Pressed += () => SelectAnvilWeightTier(idx);
                    _anvilTierButtons[i] = tierBtn;
                    _anvilTierGroup.AddChild(tierBtn);
                }

                targetRow.AddChild(_anvilTierGroup);
            }

            if (t == ToolKind.WaterTool)
            {
                _waterModeGroup = new HBoxContainer { Visible = false };
                _waterModeGroup.AddThemeConstantOverride("separation", 3);
                _waterModeGroup.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

                (WaterMode Mode, string Label, string Tip)[] waterPills =
                [
                    (WaterMode.FireHose, "Hose", "Hold Left-click to spray high-pressure Fire Hose stream"),
                    (WaterMode.FloodDump, "Flood", "Left-click to drop a massive SSFR Flood Dump deluge")
                ];

                _waterModeButtons = new Button[waterPills.Length];
                for (int i = 0; i < waterPills.Length; i++)
                {
                    WaterMode mode = waterPills[i].Mode;
                    var wBtn = UiThemeFactory.CreatePillButton(waterPills[i].Label, true, waterPills[i].Tip, 10, 7, 4);
                    wBtn.Pressed += () => SelectWaterMode(mode);
                    _waterModeButtons[i] = wBtn;
                    _waterModeGroup.AddChild(wBtn);
                }

                targetRow.AddChild(_waterModeGroup);
            }

            if (t == ToolKind.RemoteC4)
            {
                _c4CountGroup = new HBoxContainer { Visible = false };
                _c4CountGroup.AddThemeConstantOverride("separation", 3);
                _c4CountGroup.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

                _c4CountBadge = UiThemeFactory.CreatePillButton(
                    $"0/{C4DemolitionMath.MaxPlacedCharges}",
                    false,
                    "Active C4 charges (max 15) · Click or Right-click to detonate all",
                    10, 8, 4);
                _c4CountBadge.Pressed += () => ToolController.Instance?.C4?.DetonateAll();
                _c4CountGroup.AddChild(_c4CountBadge);

                targetRow.AddChild(_c4CountGroup);
            }

            if (t == ToolKind.Sculpt)
            {
                _sculptOptionsGroup = new HBoxContainer { Visible = false };
                _sculptOptionsGroup.AddThemeConstantOverride("separation", 3);
                _sculptOptionsGroup.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));

                _sculptModeBtn = UiThemeFactory.CreatePillButton("Add", true, "Toggle LMB between Add Voxels and Paint Material (R) · RMB always Carves", 10, 7, 4);
                _sculptModeBtn.Pressed += () =>
                {
                    var sculpt = ToolController.Instance?.Sculpt;
                    if (sculpt == null) return;
                    sculpt.SetMode(sculpt.PrimaryMode == SculptBrushMode.Add ? SculptBrushMode.Paint : SculptBrushMode.Add);
                    UpdateSculptControlsVisuals();
                };
                _sculptOptionsGroup.AddChild(_sculptModeBtn);

                string[] sizeLabels = ["S", "M", "L"];
                _sculptSizeButtons = new Button[sizeLabels.Length];
                for (int i = 0; i < sizeLabels.Length; i++)
                {
                    int sizeIdx = i;
                    var sBtn = UiThemeFactory.CreatePillButton(sizeLabels[i], true, $"Sculpt brush size {sizeLabels[i]} (B)", 10, 6, 4);
                    sBtn.Pressed += () =>
                    {
                        ToolController.Instance?.Sculpt?.SetBrushSizeIndex(sizeIdx);
                        UpdateSculptControlsVisuals();
                    };
                    _sculptSizeButtons[i] = sBtn;
                    _sculptOptionsGroup.AddChild(sBtn);
                }

                targetRow.AddChild(_sculptOptionsGroup);
            }
        }

        outer.AddChild(row1);
        outer.AddChild(row2);
        outer.AddChild(row3);
        return outer;
    }

    private void BuildPrebuiltPopovers()
    {
        // Save Blueprint inline popover
        _saveBpPopover = new PanelContainer
        {
            Name = "SaveBlueprintPopover",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var bpStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDarkElevated, 10, 12, 10, withShadow: true);
        bpStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _saveBpPopover.AddThemeStyleboxOverride("panel", bpStyle);

        var bpBox = new HBoxContainer();
        bpBox.AddThemeConstantOverride("separation", 6);

        var bpLbl = new Label { Text = "Blueprint Name:", VerticalAlignment = VerticalAlignment.Center };
        bpLbl.AddThemeFontSizeOverride("font_size", 11);
        bpLbl.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);

        _saveBpNameInput = new LineEdit
        {
            CustomMinimumSize = new Vector2(170f, 0f),
            PlaceholderText = "my_tower"
        };
        _saveBpNameInput.TextSubmitted += _ => SaveCurrentStructureAsBlueprint();

        var bpSaveBtn = UiThemeFactory.CreatePillButton("Save", false, null, 11, 10, 5);
        UiThemeFactory.ApplyAccentButtonStyle(
            bpSaveBtn,
            UiThemeFactory.AccentDraftBlue,
            UiThemeFactory.AccentDraftBlue.Lightened(0.10f),
            Colors.White,
            6, 10, 5);
        bpSaveBtn.Pressed += SaveCurrentStructureAsBlueprint;

        var bpCancelBtn = UiThemeFactory.CreatePillButton("×", false, "Cancel", 12, 8, 4);
        bpCancelBtn.Pressed += () => _saveBpPopover.Visible = false;

        bpBox.AddChild(bpLbl);
        bpBox.AddChild(_saveBpNameInput);
        bpBox.AddChild(bpSaveBtn);
        bpBox.AddChild(bpCancelBtn);
        _saveBpPopover.AddChild(bpBox);
        _bottomCenterAnchor.AddChild(_saveBpPopover);

        // Save / Load Arena inline popover
        _arenaPopover = new PanelContainer
        {
            Name = "ArenaPopover",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
            CustomMinimumSize = new Vector2(340f, 0f),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
        };
        var arenaStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDarkElevated, 10, 12, 10, withShadow: true);
        arenaStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _arenaPopover.AddThemeStyleboxOverride("panel", arenaStyle);

        var arenaVBox = new VBoxContainer();
        arenaVBox.AddThemeConstantOverride("separation", 7);

        var topRow = new HBoxContainer();
        UiThemeFactory.CreateSectionHeader("Save / Load Arena", "F5 / F9 Quick", topRow);
        var closeArena = UiThemeFactory.CreatePillButton("×", false, "Close", 12, 7, 2);
        closeArena.Pressed += () => _arenaPopover.Visible = false;
        topRow.AddChild(closeArena);
        arenaVBox.AddChild(topRow);

        var quickRow = new HBoxContainer();
        quickRow.AddThemeConstantOverride("separation", 5);
        var qsBtn = UiThemeFactory.CreatePillButton("Quick Save [F5]", false, null, 11, 9, 5);
        qsBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        qsBtn.Pressed += () =>
        {
            Services?.QuickSaveSnapshot();
            RebuildArenaList();
        };
        var qlBtn = UiThemeFactory.CreatePillButton("Quick Load [F9]", false, null, 11, 9, 5);
        qlBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        qlBtn.Pressed += () =>
        {
            Services?.QuickLoadSnapshot();
            _arenaPopover.Visible = false;
        };
        quickRow.AddChild(qsBtn);
        quickRow.AddChild(qlBtn);
        arenaVBox.AddChild(quickRow);

        var saveRow = new HBoxContainer();
        saveRow.AddThemeConstantOverride("separation", 5);
        _saveArenaNameInput = new LineEdit
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            PlaceholderText = "named_arena"
        };
        _saveArenaNameInput.TextSubmitted += _ => SaveNamedArena();
        var saveArenaBtn = UiThemeFactory.CreatePillButton("Save Arena", false, null, 11, 10, 5);
        UiThemeFactory.ApplyAccentButtonStyle(
            saveArenaBtn,
            UiThemeFactory.AccentDraftBlue,
            UiThemeFactory.AccentDraftBlue.Lightened(0.10f),
            Colors.White,
            6, 10, 5);
        saveArenaBtn.Pressed += SaveNamedArena;
        saveRow.AddChild(_saveArenaNameInput);
        saveRow.AddChild(saveArenaBtn);
        arenaVBox.AddChild(saveRow);

        arenaVBox.AddChild(new HSeparator());

        _arenaListContainer = new VBoxContainer();
        _arenaListContainer.AddThemeConstantOverride("separation", 4);
        arenaVBox.AddChild(_arenaListContainer);

        _arenaPopover.AddChild(arenaVBox);
        _bottomCenterAnchor.AddChild(_arenaPopover);
    }

    // --- 3. Bottom-Right Slow-Mo Pill, F1 Icon, ? Cheat-Sheet & Utilities Popover ---
    private void BuildBottomRightSlowMoControls()
    {
        _bottomRightAnchor = new VBoxContainer
        {
            Name = "BottomRightAnchor",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowHorizontal = Control.GrowDirection.Begin,
            GrowVertical = Control.GrowDirection.Begin,
            OffsetTop = -EdgeMargin,
            OffsetBottom = -EdgeMargin,
            Alignment = BoxContainer.AlignmentMode.End
        };
        _bottomRightAnchor.AddThemeConstantOverride("separation", 8);
        _root.AddChild(_bottomRightAnchor);

        // Hotkey Cheat-Sheet Popover
        _helpPopover = new PanelContainer
        {
            Name = "HotkeyCheatSheetPopover",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd
        };
        var helpStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDarkElevated, 10, 14, 10, withShadow: true);
        helpStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _helpPopover.AddThemeStyleboxOverride("panel", helpStyle);

        var helpVBox = new VBoxContainer();
        helpVBox.AddThemeConstantOverride("separation", 6);
        var helpHdr = new HBoxContainer();
        UiThemeFactory.CreateSectionHeader("Shortcuts & Controls", "ESC to close", helpHdr);
        helpVBox.AddChild(helpHdr);
        helpVBox.AddChild(new HSeparator());

        var keyGrid = new GridContainer { Columns = 2 };
        keyGrid.AddThemeConstantOverride("h_separation", 14);
        keyGrid.AddThemeConstantOverride("v_separation", 3);

        (string Key, string Desc)[] hotkeys =
        [
            ("[1] Barrel", "Place Explosive Barrel (LMB)"),
            ("[2] Fire", "Spawn Voxel Fire (Click / Drag)"),
            ("[3] Anvil", "Drop Metal Anvil (R/RMB cycles weight)"),
            ("[4] Water", "Fire Hose / Flood (RMB toggles mode)"),
            ("[5] God Hand", "Grab / Rip / Throw · RMB Shockwave"),
            ("[6] Dynamite", "Throw Dynamite (2s fuse) · RMB Lob"),
            ("[7] Antimatter", "Drop Antimatter Bomb · R Radius"),
            ("[8] C4", "LMB Attach (max 15) · RMB / G Detonate"),
            ("[9] Molotov", "Throw Molotov (Shatter + Fire) · RMB Lob"),
            ("[0] Plasma", "LMB Plasma Saw · RMB Laser Slice · R Kerf"),
            ("[I] Ion", "LMB Orbital Ion Cannon · RMB Beam Sweep"),
            ("[C] Cryo", "LMB Freeze Ray · RMB Cryo Bomb (Glass Ice)"),
            ("[M] Missile", "LMB Guided Missile · RMB Carpet Airstrike"),
            ("G", "Detonate All C4 & Barrels"),
            ("Hold Ctrl+Z", "Time Rewind (15s)"),
            ("Space / P", "Freeze Time (Orbit / Place / Weld / Sculpt)"),
            ("[ / ] / .", "Cycle Slow-Mo (0.1x–1.0x) / Step +1 Frame"),
            ("T / M / X", "Toggle Thrusters / Motors / Pistons"),
            ("V / F9", "Stress X-Ray View / Reset Map"),
            ("WASD / Q / E", "Pan / Rotate 90° · Scroll Zoom"),
            ("H / F1", "Hide HUD / Engine Customizer")
        ];

        foreach (var (k, d) in hotkeys)
        {
            var kl = new Label { Text = k };
            kl.AddThemeFontSizeOverride("font_size", 11);
            kl.AddThemeColorOverride("font_color", UiThemeFactory.AccentDraftBlue);

            var dl = new Label { Text = d };
            dl.AddThemeFontSizeOverride("font_size", 11);
            dl.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

            keyGrid.AddChild(kl);
            keyGrid.AddChild(dl);
        }

        helpVBox.AddChild(keyGrid);
        _helpPopover.AddChild(helpVBox);
        _bottomRightAnchor.AddChild(_helpPopover);

        // Clean Utility Clear Popover
        _utilityPopover = new PanelContainer
        {
            Name = "UtilityClearPopover",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd
        };
        var utilStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDarkElevated, 10, 10, 10, withShadow: true);
        utilStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _utilityPopover.AddThemeStyleboxOverride("panel", utilStyle);

        var utilBox = new VBoxContainer { CustomMinimumSize = new Vector2(156f, 0f) };
        utilBox.AddThemeConstantOverride("separation", 5);
        utilBox.AddChild(UiThemeFactory.CreateSectionHeader("Arena Utilities"));

        var clearShardsBtn = UiThemeFactory.CreatePillButton("Clear Shards", false, "Remove loose shattered debris shards", 11, 10, 5);
        clearShardsBtn.Pressed += () =>
        {
            Services?.Structural?.ClearTinyShards();
            Services?.Audio?.PlayUiClick(1.0f);
            ShowToast("Shards Cleared");
            _utilityPopover.Visible = false;
        };

        var extinguishBtn = UiThemeFactory.CreatePillButton("Extinguish", false, "Extinguish all active fires & burning fuel puddles", 11, 10, 5);
        extinguishBtn.Pressed += () =>
        {
            Services?.ElementalFire?.ExtinguishAll();
            Services?.Audio?.PlayUiClick(1.0f);
            ShowToast("Fires Extinguished");
            _utilityPopover.Visible = false;
        };

        var clearWaterBtn = UiThemeFactory.CreatePillButton("Clear Water", false, "Evaporate all GPU water particles", 11, 10, 5);
        clearWaterBtn.Pressed += () =>
        {
            Services?.FluidWater?.ClearAllWater();
            Services?.Audio?.PlayUiClick(1.0f);
            ShowToast("Water Cleared");
            _utilityPopover.Visible = false;
        };

        var clearAllBtn = UiThemeFactory.CreatePillButton("Clear All", false, "Wipe structures, rubble, props, water, and fire", 11, 10, 5);
        UiThemeFactory.ApplyAccentButtonStyle(
            clearAllBtn,
            new Color(UiThemeFactory.AccentVermilion.R, UiThemeFactory.AccentVermilion.G, UiThemeFactory.AccentVermilion.B, 0.72f),
            UiThemeFactory.AccentVermilion,
            Colors.White,
            6, 10, 5);
        clearAllBtn.Pressed += () =>
        {
            Services?.ElementalFire?.ExtinguishAll();
            Services?.FluidWater?.ClearAllWater();
            Services?.Props?.ClearProps();
            ClearToolControllerState();
            Services?.Structural?.ClearAll(clearRubble: true);
            Services?.TimeRewind?.ClearHistory();
            Services?.Audio?.PlayUiClick(0.85f);
            ShowToast("Arena Cleared");
            _utilityPopover.Visible = false;
        };

        utilBox.AddChild(clearShardsBtn);
        utilBox.AddChild(extinguishBtn);
        utilBox.AddChild(clearWaterBtn);
        utilBox.AddChild(new HSeparator());
        utilBox.AddChild(clearAllBtn);
        _utilityPopover.AddChild(utilBox);
        _bottomRightAnchor.AddChild(_utilityPopover);

        // Main Bottom-Right Multi-Speed Slow-Mo & Freeze Time Glass Pill
        _bottomRightPillPanel = new PanelContainer
        {
            Name = "SlowMoPill",
            MouseFilter = Control.MouseFilterEnum.Stop,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd
        };
        var pillStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDark, 12, 8, 6, withShadow: true);
        pillStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        _bottomRightPillPanel.AddThemeStyleboxOverride("panel", pillStyle);

        var pillRow = new HBoxContainer();
        pillRow.AddThemeConstantOverride("separation", 4);

        _pauseBtn = UiThemeFactory.CreatePillButton("Freeze", true, "Freeze / Resume Time (Space / P) — orbit, place, weld & sculpt freely while frozen!", 11, 8, 5);
        _pauseBtn.Pressed += () => Services?.TogglePause();
        pillRow.AddChild(_pauseBtn);

        _stepFrameBtn = UiThemeFactory.CreatePillButton("▸|", false, "Step +1 Physics Frame (.)", 11, 7, 5);
        _stepFrameBtn.Visible = false;
        _stepFrameBtn.Pressed += () => Services?.StepSingleFrame();
        pillRow.AddChild(_stepFrameBtn);

        _speedButtons.Clear();
        foreach (float preset in SandboxServices.SlowMoPresets)
        {
            float s = preset;
            string lbl = s >= 0.99f ? "1x" : $"{s.ToString("0.##", CultureInfo.InvariantCulture)}x";
            string tip = s >= 0.99f ? "Real-Time 1.0x ([ / ] to cycle)" : $"Slow-Mo {s:0.##}x ([ / ] to cycle, Space toggles)";
            var sBtn = UiThemeFactory.CreatePillButton(lbl, true, tip, 10, 7, 5);
            sBtn.Pressed += () => Services?.SetTimeScale(s);
            _speedButtons.Add((s, sBtn));
            pillRow.AddChild(sBtn);
        }

        _muteAudioBtn = UiThemeFactory.CreatePillButton("SFX", true, "Mute / Unmute Sound Effects (F2)", 11, 8, 5);
        _muteAudioBtn.Pressed += () =>
        {
            if (Services?.Audio == null) return;
            bool muted = Services.Audio.ToggleMuted();
            _muteAudioBtn.Text = muted ? "Muted" : "SFX";
            _muteAudioBtn.SetPressedNoSignal(muted);
            ShowToast(muted ? "Audio Muted (F2)" : "Audio Unmuted (F2)");
        };

        _customizerBtn = UiThemeFactory.CreatePillButton("F1", true, "Open Live Engine Customizer Drawer (F1)", 11, 9, 5);
        _customizerBtn.Pressed += () => Services?.ToggleCustomizer();

        _helpBtn = UiThemeFactory.CreatePillButton("?", true, "Hotkey Cheat-Sheet", 11, 8, 5);
        _helpBtn.Pressed += () =>
        {
            bool next = !_helpPopover.Visible;
            CloseAllPopovers();
            _helpPopover.Visible = next;
            _helpBtn.SetPressedNoSignal(next);
            QueueResponsiveLayout();
        };

        _utilityBtn = UiThemeFactory.CreatePillButton("⋯", true, "Utilities: Clear Shards, Extinguish, Clear All", 12, 8, 5);
        _utilityBtn.Pressed += () =>
        {
            bool next = !_utilityPopover.Visible;
            CloseAllPopovers();
            _utilityPopover.Visible = next;
            _utilityBtn.SetPressedNoSignal(next);
            QueueResponsiveLayout();
        };

        pillRow.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));
        pillRow.AddChild(_muteAudioBtn);
        pillRow.AddChild(_customizerBtn);
        pillRow.AddChild(_helpBtn);
        pillRow.AddChild(_utilityBtn);

        _bottomRightPillPanel.AddChild(pillRow);
        _bottomRightAnchor.AddChild(_bottomRightPillPanel);
    }

    // ------------------------------------------------------------------------
    // Dynamic Catalog & Blueprint Builders
    // ------------------------------------------------------------------------
    private void RebuildMaterialSwatches()
    {
        var svc = Services;
        if (svc == null) return;

        foreach (Node child in _materialSwatchContainer.GetChildren())
            child.QueueFree();
        _materialButtons.Clear();

        int index = 1;
        foreach (var kv in svc.Catalog.Materials)
        {
            var mat = kv.Value;
            string mid = mat.Id;
            var swatchColor = UiThemeFactory.ParseHexOrDefault(mat.AlbedoHex, Colors.Gray);
            string keyHint = index <= 5 ? $"[{index}] " : "";
            string tip = $"{keyHint}{mat.DisplayName}\nComp: {mat.CompressionLimit:0.#} · Span: {mat.MaxCantileverSpan} · HP: {mat.BaseHp:0}";
            if (mat.Flammability > 0.05f) tip += " · Flammable";

            var btn = new Button
            {
                ToggleMode = true,
                FocusMode = Control.FocusModeEnum.None,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
                CustomMinimumSize = new Vector2(24f, 24f),
                TooltipText = tip,
                Icon = UiThemeFactory.BuildSwatchTexture(swatchColor, 14),
                IconAlignment = HorizontalAlignment.Center
            };
            btn.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButton, UiThemeFactory.BorderHairline, 6, 3, 3));
            btn.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButtonHover, UiThemeFactory.BorderHairlineStrong, 6, 3, 3));
            btn.AddThemeStyleboxOverride("pressed", UiThemeFactory.CreateButtonStyle(UiThemeFactory.GlassLight, UiThemeFactory.GlassLight, 6, 3, 3));
            btn.AddThemeStyleboxOverride("hover_pressed", UiThemeFactory.CreateButtonStyle(UiThemeFactory.GlassLightHover, UiThemeFactory.GlassLightHover, 6, 3, 3));

            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.SelectedMaterialId = mid;
                if (!(Services.ActiveMode == SandboxMode.Tool && Services.ActiveTool == ToolKind.Sculpt))
                    Services.SetMode(SandboxMode.Build);
                _lastMaterialId = mid;
                UpdateMaterialSelectionVisuals();
            };

            _materialButtons[mid] = btn;
            _materialSwatchContainer.AddChild(btn);
            index++;
        }

        UpdateMaterialSelectionVisuals();
    }

    private void RebuildBlueprintButtons()
    {
        var svc = Services;
        if (svc == null) return;

        foreach (Node child in _blueprintListContainer.GetChildren())
            child.QueueFree();
        _blueprintButtons.Clear();
        _blueprintPaths.Clear();

        void AddDir(string dirPath, bool isCustom)
        {
            foreach (string name in BlueprintIO.ListJsonNames(dirPath))
            {
                string fullPath = Path.Combine(dirPath, $"{name}.json");
                if (_blueprintPaths.ContainsKey(name)) continue;
                _blueprintPaths[name] = fullPath;

                string bpName = name;
                string display = FormatDisplayName(bpName);
                string tip = isCustom ? $"Stamp custom blueprint '{display}'" : $"Stamp starter blueprint '{display}'";
                var btn = UiThemeFactory.CreatePillButton(display, true, tip, 11, 9, 5);
                btn.Pressed += () =>
                {
                    svc.SelectedBlueprintName = bpName;
                    SelectAndPreviewCurrentBlueprint();
                    svc.SetMode(SandboxMode.PrebuiltStamp);
                };
                _blueprintButtons[bpName] = btn;
                _blueprintListContainer.AddChild(btn);
            }
        }

        AddDir(svc.StarterBlueprintsDir, isCustom: false);
        AddDir(svc.UserBlueprintsDir, isCustom: true);

        if (_blueprintButtons.Count == 0)
        {
            var empty = new Label { Text = "No blueprints found" };
            empty.AddThemeFontSizeOverride("font_size", 11);
            empty.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
            _blueprintListContainer.AddChild(empty);
        }
        else
        {
            UpdateBlueprintSelectionVisuals();
        }
    }

    private void RebuildPropButtons()
    {
        var svc = Services;
        if (svc == null) return;

        foreach (Node child in _propsContainer.GetChildren())
            child.QueueFree();
        _propButtons.Clear();

        foreach (var kv in svc.Catalog.Props)
        {
            var prop = kv.Value;
            string pid = prop.Id;
            var dotColor = UiThemeFactory.ParseHexOrDefault(prop.AlbedoHex, UiThemeFactory.AccentAmber);
            string tip = $"{prop.DisplayName} ({prop.Mass:0} kg)";
            if (prop.BlastRadius > 0.1f) tip += $" · Blast {prop.BlastRadius:0.#}m";
            if (prop.SkitterSec > 0.1f) tip += " · Jetting Skitter + Fuel Puddle";

            var btn = UiThemeFactory.CreatePillButton(prop.DisplayName, true, tip, 11, 10, 5);
            btn.Icon = UiThemeFactory.BuildSwatchTexture(dotColor, 10);
            btn.Pressed += () =>
            {
                svc.SelectedPropId = pid;
                svc.SetMode(SandboxMode.PropPlace);
                UpdatePropSelectionVisuals();
            };
            _propButtons[pid] = btn;
            _propsContainer.AddChild(btn);
        }

        _propsContainer.AddChild(UiThemeFactory.CreateHairlineVDivider(18f));
        (string Id, string Label, string Tip, Color Swatch)[] vehicles =
        [
            ("vehicle_sedan", "Sedan", "Stamp 100% breakable Red Sport Sedan with 45° diagonal wedge wheels (R rotates 90°)", new Color(0.84f, 0.14f, 0.14f)),
            ("vehicle_pickup", "Pickup", "Stamp 100% breakable Blue Crew-Cab Pickup Truck with 45° diagonal wedge off-road wheels (R rotates 90°)", new Color(0.16f, 0.36f, 0.78f)),
            ("vehicle_tanker", "Fuel Tanker", "Stamp 100% breakable Chrome & Red Fuel Tanker Semi-Truck with 10 wedge wheels & live explosive fuel cores!", new Color(0.92f, 0.94f, 0.96f))
        ];
        foreach (var (vid, vlabel, vtip, vswatch) in vehicles)
        {
            string idCopy = vid;
            var vbtn = UiThemeFactory.CreatePillButton(vlabel, true, vtip, 11, 9, 5);
            vbtn.Icon = UiThemeFactory.BuildSwatchTexture(vswatch, 10);
            vbtn.Pressed += () =>
            {
                svc.SelectedPropId = idCopy;
                svc.SetMode(SandboxMode.PropPlace);
                UpdatePropSelectionVisuals();
            };
            _propButtons[idCopy] = vbtn;
            _propsContainer.AddChild(vbtn);
        }

        UpdatePropSelectionVisuals();
    }

    private void RebuildArenaList()
    {
        var svc = Services;
        if (svc == null) return;

        foreach (Node child in _arenaListContainer.GetChildren())
            child.QueueFree();

        var names = BlueprintIO.ListJsonNames(svc.UserArenasDir)
            .Where(n => !string.Equals(n, "_quicksave", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (names.Count == 0)
        {
            var none = new Label { Text = "No named arenas saved yet." };
            none.AddThemeFontSizeOverride("font_size", 11);
            none.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
            _arenaListContainer.AddChild(none);
            return;
        }

        foreach (string arenaName in names)
        {
            string an = arenaName;
            var btn = UiThemeFactory.CreatePillButton($"Load: {FormatDisplayName(an)}", false, $"Load arena '{an}'", 11, 10, 5);
            btn.Alignment = HorizontalAlignment.Left;
            btn.Pressed += () => LoadNamedArena(an);
            _arenaListContainer.AddChild(btn);
        }
    }

    // ------------------------------------------------------------------------
    // Actions: Prebuilts, Arenas, Wind, Slice, Water, C4
    // ------------------------------------------------------------------------
    private void SelectAndPreviewCurrentBlueprint()
    {
        var svc = Services;
        if (svc == null) return;

        string name = svc.SelectedBlueprintName;
        if (!_blueprintPaths.TryGetValue(name, out string? path) && _blueprintPaths.Count > 0)
        {
            var first = _blueprintPaths.First();
            name = first.Key;
            path = first.Value;
            svc.SelectedBlueprintName = name;
        }

        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                var doc = BlueprintIO.LoadFile(path);
                if (doc != null)
                    svc.Builder?.SetPreviewBlueprint(doc);
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[MinimalSandboxHud] Failed to load blueprint '{path}': {ex.Message}");
            }
        }

        UpdateBlueprintSelectionVisuals();
    }

    private void SaveCurrentStructureAsBlueprint()
    {
        var svc = Services;
        if (svc?.Structural == null) return;

        string rawName = SanitizeFileName(_saveBpNameInput.Text, "custom_blueprint");
        var exported = svc.Structural.ExportToBlueprint(rawName, "blueprint");
        if (svc.Props != null) exported.Props = svc.Props.ExportProps();
        if (exported.Pieces.Count == 0)
        {
            ShowToast("Nothing to Save (Place pieces first)");
            return;
        }

        var normalized = BlueprintIO.NormalizeAsBlueprint(exported, rawName);
        string dest = Path.Combine(svc.UserBlueprintsDir, $"{rawName}.json");
        try
        {
            BlueprintIO.SaveFile(dest, normalized);
            svc.SelectedBlueprintName = rawName;
            RebuildBlueprintButtons();
            SelectAndPreviewCurrentBlueprint();
            svc.Audio?.PlayUiClick(1.22f);
            ShowToast($"Saved Blueprint '{FormatDisplayName(rawName)}' ({normalized.Pieces.Count} pcs)");
        }
        catch (Exception ex)
        {
            GD.PushError($"[MinimalSandboxHud] Save blueprint failed: {ex.Message}");
            ShowToast("Failed to Save Blueprint");
        }

        _saveBpPopover.Visible = false;
    }

    private void SaveNamedArena()
    {
        var svc = Services;
        if (svc?.Structural == null) return;

        string rawName = SanitizeFileName(_saveArenaNameInput.Text, $"arena_{DateTime.Now:HHmmss}");
        var doc = svc.Structural.ExportToBlueprint(rawName, "arena");
        if (svc.Props != null) doc.Props = svc.Props.ExportProps();

        string dest = Path.Combine(svc.UserArenasDir, $"{rawName}.json");
        try
        {
            BlueprintIO.SaveFile(dest, doc);
            RebuildArenaList();
            svc.Audio?.PlayUiClick(1.22f);
            ShowToast($"Saved Arena '{FormatDisplayName(rawName)}' ({doc.Pieces.Count} pcs)");
        }
        catch (Exception ex)
        {
            GD.PushError($"[MinimalSandboxHud] Save arena failed: {ex.Message}");
            ShowToast("Failed to Save Arena");
        }
    }

    private void LoadNamedArena(string arenaName)
    {
        var svc = Services;
        if (svc?.Structural == null) return;

        string path = Path.Combine(svc.UserArenasDir, $"{arenaName}.json");
        try
        {
            var doc = BlueprintIO.LoadFile(path);
            if (doc == null)
            {
                ShowToast($"Arena '{arenaName}' not found");
                return;
            }

            svc.ElementalFire?.ExtinguishAll();
            svc.FluidWater?.ClearAllWater();
            svc.Props?.ClearProps();
            svc.TimeRewind?.ClearHistory();
            svc.Structural.StampBlueprint(doc, new GridPos(0, 0, 0), 0, clearFirst: true);
            if (svc.Props != null)
            {
                foreach (var p in doc.Props)
                    svc.Props.SpawnProp(p.Prop, new Vector3(p.Pos[0], p.Pos[1], p.Pos[2]), p.RotDeg);
            }

            svc.Audio?.PlayUiClick(0.95f);
            ShowToast($"Loaded Arena '{FormatDisplayName(arenaName)}'");
            _arenaPopover.Visible = false;
        }
        catch (Exception ex)
        {
            GD.PushError($"[MinimalSandboxHud] Load arena failed: {ex.Message}");
            ShowToast("Failed to Load Arena");
        }
    }

    private void StepSliceLayer(int delta)
    {
        var cam = Services?.Camera;
        if (cam == null) return;
        int cur = cam.ActiveSliceLayer;
        int next = cur >= 900
            ? (delta < 0 ? 4 : 0)
            : Math.Clamp(cur + delta, 0, 24);
        cam.SetSliceLayer(next);
        Services?.Audio?.PlayUiClick(1.06f);
    }

    private void ToggleSliceMode()
    {
        var cam = Services?.Camera;
        if (cam == null) return;
        cam.SetSliceLayer(cam.ActiveSliceLayer >= 900 ? 2 : 999);
        Services?.Audio?.PlayUiClick(1.02f);
    }

    private void SelectAnvilWeightTier(int tierIndex)
    {
        var anvil = ToolController.Instance?.Anvil;
        if (anvil != null)
        {
            anvil.SetWeightTier(tierIndex);
            _lastAnvilTierIndex = anvil.SelectedTierIndex;
        }
        else
        {
            _lastAnvilTierIndex = Math.Clamp(tierIndex, 0, AnvilTool.WeightTiers.Length - 1);
        }

        if (Services != null && (Services.ActiveMode != SandboxMode.Tool || Services.ActiveTool != ToolKind.MetalAnvil))
        {
            Services.SetTool(ToolKind.MetalAnvil);
        }

        UpdateAnvilTierVisuals();
    }

    private void SelectWaterMode(WaterMode mode)
    {
        var svc = Services;
        if (svc == null) return;
        svc.Catalog.Tools.Water.Mode = mode;
        svc.NotifyCatalogEdited();
        if (svc.ActiveMode != SandboxMode.Tool || svc.ActiveTool != ToolKind.WaterTool)
            svc.SetTool(ToolKind.WaterTool);
        svc.Audio?.PlayUiClick(mode == WaterMode.FireHose ? 1.15f : 0.90f);
        UpdateWaterModeVisuals();
    }

    private void ApplyWindPreset(float speed, float gust, string toast)
    {
        var svc = Services;
        if (svc == null) return;
        svc.Catalog.Atmosphere.WindSpeed = speed;
        svc.Catalog.Atmosphere.WindGustAmplitude = gust;
        svc.NotifyCatalogEdited();
        PushImmediateWindIndicator();
        SyncWindVisuals();
        svc.Audio?.PlayUiClick(1.08f);
        ShowToast(toast);
    }

    private void PushImmediateWindIndicator()
    {
        var svc = Services;
        if (svc == null) return;
        var atm = svc.Catalog.Atmosphere;
        float rad = Mathf.DegToRad(atm.WindDirectionDeg);
        var windVec = new Vector3(Mathf.Cos(rad) * atm.WindSpeed, 0f, Mathf.Sin(rad) * atm.WindSpeed);
        svc.TestbedPlate?.SetWindIndicator(windVec);
        RenderingServer.GlobalShaderParameterSet("u_wind_vec", windVec);
    }

    private void ClearToolControllerState()
    {
        if (ToolController.Instance != null)
        {
            ToolController.Instance.ClearAllToolState();
        }
        else
        {
            ResolveToolController();
            if (_toolControllerNode != null && _clearToolStateMethod != null)
            {
                try { _clearToolStateMethod.Invoke(_toolControllerNode, null); }
                catch { /* non-fatal */ }
            }
        }
        _lastArmedC4Count = 0;
        UpdateArmedC4Badges(0);
    }

    private void TriggerDetonateC4()
    {
        if (ToolController.Instance != null)
        {
            ToolController.Instance.DetonateAll();
            int remaining = ToolController.Instance.ArmedC4Count;
            _lastArmedC4Count = remaining;
            UpdateArmedC4Badges(remaining);
            return;
        }

        ResolveToolController();
        if (_toolControllerNode != null && _detonateMethod != null)
        {
            try
            {
                _detonateMethod.Invoke(_toolControllerNode, null);
                int remaining = QueryArmedC4Count();
                _lastArmedC4Count = remaining;
                UpdateArmedC4Badges(remaining);
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[MinimalSandboxHud] Detonation invoke warning: {ex.Message}");
            }
        }
    }

    private void ResolveToolController()
    {
        if (_toolControllerNode != null && IsInstanceValid(_toolControllerNode)) return;
        _toolControllerNode = GetTree()?.GetFirstNodeInGroup("tool_controller");
        if (_toolControllerNode == null) return;

        var type = _toolControllerNode.GetType();
        _armedC4Prop = type.GetProperty("ArmedC4Count", BindingFlags.Public | BindingFlags.Instance);
        _detonateMethod = type.GetMethod("DetonateAll", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
            ?? type.GetMethod("DetonateC4", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        _clearToolStateMethod = type.GetMethod("ClearAllToolState", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
    }

    private int QueryArmedC4Count()
    {
        if (ToolController.Instance != null)
            return ToolController.Instance.ArmedC4Count;

        ResolveToolController();
        if (_toolControllerNode == null || _armedC4Prop == null) return 0;
        try
        {
            return _armedC4Prop.GetValue(_toolControllerNode) is int count ? count : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------------
    // Visual State Synchronization
    // ------------------------------------------------------------------------
    private void SyncAllHudState()
    {
        var svc = Services;
        if (svc == null) return;

        OnModeChanged(svc.ActiveMode);
        OnToolChanged(svc.ActiveTool);
        OnTimeScaleChanged(svc.TimeScale, svc.IsPaused);
        OnStressOverlayChanged(svc.StressOverlayEnabled);
        OnCustomizerVisibilityChanged(svc.CustomizerOpen);
        SyncCinemaStripVisuals();
        UpdatePieceSelectionVisuals();
        UpdateMaterialSelectionVisuals();
        UpdatePropSelectionVisuals();
        UpdateAnvilTierVisuals();
        UpdateWaterModeVisuals();
        UpdatePlaceModeVisuals();
        SyncWindVisuals();
        UpdateArmedC4Badges(QueryArmedC4Count());
    }

    private void UpdatePlaceModeVisuals()
    {
        var svc = Services;
        if (svc == null) return;

        bool weldActive = svc.PlaceWeldSubMode;
        foreach (var kv in _placeItemButtons)
            kv.Value.SetPressedNoSignal(!weldActive && kv.Key == svc.SelectedPlaceItem);

        if (_placeWeldBtn != null)
            _placeWeldBtn.SetPressedNoSignal(weldActive);

        if (_placeDynamicBtn != null)
        {
            _placeDynamicBtn.SetPressedNoSignal(svc.PlaceAsDynamic);
            _placeDynamicBtn.Text = svc.PlaceAsDynamic ? "Dynamic" : "Static";
        }
    }

    private void OnModeChanged(SandboxMode mode)
    {
        foreach (var kv in _modeButtons)
            kv.Value.SetPressedNoSignal(kv.Key == mode);

        bool sculptSelected = mode == SandboxMode.Tool && Services?.ActiveTool == ToolKind.Sculpt;
        _buildMetaStrip.Visible = mode == SandboxMode.Build || sculptSelected;
        if (_buildPlaceExtraControls != null)
            _buildPlaceExtraControls.Visible = mode == SandboxMode.Build;

        _buildRow.Visible = mode == SandboxMode.Build;
        _prebuiltsRow.Visible = mode == SandboxMode.PrebuiltStamp;
        _propsRow.Visible = mode == SandboxMode.PropPlace;
        _toolsRow.Visible = mode == SandboxMode.Tool;

        UpdatePlaceModeVisuals();
        UpdateSculptControlsVisuals();
        UpdateArmedC4Badges(Math.Max(0, _lastArmedC4Count));
        QueueResponsiveLayout();
    }

    private void OnToolChanged(ToolKind tool)
    {
        foreach (var kv in _toolButtons)
            kv.Value.SetPressedNoSignal(kv.Key == tool);

        _anvilTierGroup.Visible = tool == ToolKind.MetalAnvil;
        _waterModeGroup.Visible = tool == ToolKind.WaterTool;
        _c4CountGroup.Visible = tool == ToolKind.RemoteC4;
        if (_sculptOptionsGroup != null)
            _sculptOptionsGroup.Visible = tool == ToolKind.Sculpt;

        bool inToolMode = Services?.ActiveMode == SandboxMode.Tool;
        if (inToolMode)
        {
            _buildMetaStrip.Visible = tool == ToolKind.Sculpt;
            if (_buildPlaceExtraControls != null)
                _buildPlaceExtraControls.Visible = false;
        }

        UpdateAnvilTierVisuals();
        UpdateWaterModeVisuals();
        UpdateSculptControlsVisuals();
        UpdateArmedC4Badges(Math.Max(0, _lastArmedC4Count));
        QueueResponsiveLayout();
    }

    private void UpdateSculptControlsVisuals()
    {
        var sculpt = ToolController.Instance?.Sculpt;
        if (_sculptModeBtn != null)
        {
            bool isPaint = sculpt?.PrimaryMode == SculptBrushMode.Paint;
            _sculptModeBtn.Text = isPaint ? "Paint" : "Add";
            _sculptModeBtn.SetPressedNoSignal(isPaint);
        }

        int sizeIdx = sculpt?.BrushSizeIndex ?? 1;
        for (int i = 0; i < _sculptSizeButtons.Length; i++)
            _sculptSizeButtons[i].SetPressedNoSignal(i == sizeIdx);
    }

    private void OnTimeScaleChanged(float scale, bool paused)
    {
        _pauseBtn.SetPressedNoSignal(paused);
        _pauseBtn.Text = paused ? "❄ Frozen" : "Freeze";
        _stepFrameBtn.Visible = paused;
        if (_freezeBannerPanel != null)
            _freezeBannerPanel.Visible = paused;

        if (paused)
        {
            UiThemeFactory.ApplyAccentButtonStyle(
                _pauseBtn,
                new Color(0.14f, 0.72f, 0.94f, 0.95f),
                new Color(0.24f, 0.84f, 1.00f, 1.0f),
                new Color(0.04f, 0.08f, 0.12f, 1.0f),
                6, 8, 5);
        }
        else
        {
            _pauseBtn.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButton, UiThemeFactory.BorderHairline, 6, 8, 5));
            _pauseBtn.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButtonHover, UiThemeFactory.BorderHairlineStrong, 6, 8, 5));
            _pauseBtn.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);
            _pauseBtn.AddThemeColorOverride("font_hover_color", Colors.White);
        }

        for (int i = 0; i < _speedButtons.Count; i++)
        {
            var (preset, btn) = _speedButtons[i];
            bool active = !paused && MathF.Abs(preset - scale) < 0.03f;
            btn.SetPressedNoSignal(active);

            if (active && preset < 0.99f)
            {
                UiThemeFactory.ApplyAccentButtonStyle(
                    btn,
                    UiThemeFactory.AccentAmberBg,
                    UiThemeFactory.AccentAmber,
                    UiThemeFactory.InkDark,
                    6, 7, 5);
            }
            else if (active)
            {
                btn.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.GlassLight, UiThemeFactory.GlassLight, 6, 7, 5));
                btn.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.GlassLightHover, UiThemeFactory.GlassLightHover, 6, 7, 5));
                btn.AddThemeColorOverride("font_color", UiThemeFactory.InkDark);
                btn.AddThemeColorOverride("font_hover_color", UiThemeFactory.InkDark);
            }
            else
            {
                btn.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButton, UiThemeFactory.BorderHairline, 6, 7, 5));
                btn.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButtonHover, UiThemeFactory.BorderHairlineStrong, 6, 7, 5));
                btn.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);
                btn.AddThemeColorOverride("font_hover_color", Colors.White);
            }
        }

        QueueResponsiveLayout();
    }

    private void OnStressOverlayChanged(bool enabled)
    {
        if (_stressViewBtn == null) return;
        _stressViewBtn.SetPressedNoSignal(enabled);
        if (enabled)
        {
            UiThemeFactory.ApplyAccentButtonStyle(
                _stressViewBtn,
                UiThemeFactory.AccentVermilion,
                UiThemeFactory.AccentVermilionHover,
                Colors.White,
                6, 8, 4);
        }
        else
        {
            _stressViewBtn.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButton, UiThemeFactory.BorderHairline, 6, 8, 4));
            _stressViewBtn.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButtonHover, UiThemeFactory.BorderHairlineStrong, 6, 8, 4));
            _stressViewBtn.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);
            _stressViewBtn.AddThemeColorOverride("font_hover_color", Colors.White);
        }
    }

    private void OnMapChanged(DestructionSandbox.Voxel.SandboxMapKind _)
    {
        SyncCinemaStripVisuals();
    }

    private void OnHudVisibilityChanged(bool visible)
    {
        _root.Visible = visible;
        if (!visible) CloseAllPopovers();
    }

    private void OnCustomizerVisibilityChanged(bool open)
    {
        _customizerBtn.SetPressedNoSignal(open);
    }

    private void OnCatalogChanged()
    {
        RebuildMaterialSwatches();
        SyncCinemaStripVisuals();
        SyncWindVisuals();
        UpdateAnvilTierVisuals();
        UpdateWaterModeVisuals();
        QueueResponsiveLayout();
    }

    private void OnLightingPresetChanged(LightingPresetKind preset)
    {
        SyncCinemaStripVisuals();
    }

    private void OnLensModeChanged(CameraLensMode mode)
    {
        SyncCinemaStripVisuals();
    }

    private void SyncCinemaStripVisuals()
    {
        var svc = Services;
        if (svc == null) return;

        var activePreset = svc.Catalog.Atmosphere.LightingPreset;
        foreach (var kv in _lightingButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activePreset);

        var activeLens = svc.Camera?.LensMode ?? svc.Catalog.Atmosphere.LensMode;
        foreach (var kv in _lensButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activeLens);

        var activeMap = svc.ActiveMap;
        foreach (var kv in _mapButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activeMap);

        OnStressOverlayChanged(svc.StressOverlayEnabled);
    }

    private void OnStatusToastRequested(string message)
    {
        // Suppress premature 33ms frame governor toast during the initial 2.0s startup warmup
        if ((_startupElapsedSec < 2.0f || (Services?.SimTime ?? 0f) < 2.0f)
            && message.Contains("Frame Governor", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Suppress frame-0 bootstrap initialization toasts so opening showcase frame stays spotless
        if (_startupElapsedSec < 0.08f)
            return;

        ShowToast(message);
    }

    private void UpdatePieceSelectionVisuals()
    {
        string sel = Services?.SelectedPieceId ?? "wall";
        foreach (var kv in _pieceButtons)
            kv.Value.SetPressedNoSignal(string.Equals(kv.Key, sel, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateMaterialSelectionVisuals()
    {
        string sel = Services?.SelectedMaterialId ?? "concrete";
        foreach (var kv in _materialButtons)
            kv.Value.SetPressedNoSignal(string.Equals(kv.Key, sel, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateBlueprintSelectionVisuals()
    {
        string sel = Services?.SelectedBlueprintName ?? "";
        foreach (var kv in _blueprintButtons)
            kv.Value.SetPressedNoSignal(string.Equals(kv.Key, sel, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdatePropSelectionVisuals()
    {
        string sel = Services?.SelectedPropId ?? "explosive_barrel";
        foreach (var kv in _propButtons)
            kv.Value.SetPressedNoSignal(string.Equals(kv.Key, sel, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateAnvilTierVisuals()
    {
        int activeIdx = ToolController.Instance?.Anvil?.SelectedTierIndex
            ?? (_lastAnvilTierIndex >= 0 ? _lastAnvilTierIndex : AnvilTool.DefaultTierIndex);
        _lastAnvilTierIndex = activeIdx;

        for (int i = 0; i < _anvilTierButtons.Length; i++)
            _anvilTierButtons[i].SetPressedNoSignal(i == activeIdx);
    }

    private void UpdateWaterModeVisuals()
    {
        WaterMode active = Services?.Catalog.Tools.Water.Mode ?? WaterMode.FireHose;
        if (_waterModeButtons.Length >= 2)
        {
            _waterModeButtons[0].SetPressedNoSignal(active == WaterMode.FireHose);
            _waterModeButtons[1].SetPressedNoSignal(active == WaterMode.FloodDump);
        }
    }

    private void UpdateArmedC4Badges(int armedCount)
    {
        int c4Count = ToolController.Instance?.C4?.ArmedCount ?? Math.Max(0, _lastC4OnlyCount);
        bool hasArmed = armedCount > 0;
        string text = armedCount > 1 ? $"Detonate ×{armedCount} (G)" : "Detonate (G)";
        _detonateInlineBtn.Text = text;
        _detonateHeaderBtn.Text = text;

        bool inToolMode = Services?.ActiveMode == SandboxMode.Tool;
        bool c4Selected = inToolMode && Services?.ActiveTool == ToolKind.RemoteC4;
        _detonateInlineBtn.Visible = hasArmed && !c4Selected;
        _detonateHeaderBtn.Visible = hasArmed && !inToolMode;

        if (_c4CountBadge != null)
        {
            if (c4Count >= C4DemolitionMath.MaxPlacedCharges)
            {
                _c4CountBadge.Text = $"{c4Count}/{C4DemolitionMath.MaxPlacedCharges} MAX · RMB";
                UiThemeFactory.ApplyAccentButtonStyle(
                    _c4CountBadge,
                    UiThemeFactory.AccentVermilion,
                    UiThemeFactory.AccentVermilionHover,
                    Colors.White,
                    6, 8, 4);
            }
            else if (c4Count > 0)
            {
                _c4CountBadge.Text = $"{c4Count}/{C4DemolitionMath.MaxPlacedCharges} · RMB";
                UiThemeFactory.ApplyAccentButtonStyle(
                    _c4CountBadge,
                    UiThemeFactory.AccentVermilion,
                    UiThemeFactory.AccentVermilionHover,
                    Colors.White,
                    6, 8, 4);
            }
            else
            {
                _c4CountBadge.Text = $"0/{C4DemolitionMath.MaxPlacedCharges}";
                _c4CountBadge.AddThemeStyleboxOverride("normal", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButton, UiThemeFactory.BorderHairline, 6, 8, 4));
                _c4CountBadge.AddThemeStyleboxOverride("hover", UiThemeFactory.CreateButtonStyle(UiThemeFactory.SurfaceButtonHover, UiThemeFactory.BorderHairlineStrong, 6, 8, 4));
                _c4CountBadge.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
                _c4CountBadge.AddThemeColorOverride("font_hover_color", Colors.White);
            }
        }

        QueueResponsiveLayout();
    }

    private void SyncWindVisuals()
    {
        var atm = Services?.Catalog.Atmosphere;
        if (atm == null) return;

        float deg = ((atm.WindDirectionDeg % 360f) + 360f) % 360f;
        _windReadoutLabel.Text = $"{deg.ToString("0", CultureInfo.InvariantCulture)}° · {atm.WindSpeed.ToString("0.0", CultureInfo.InvariantCulture)}m/s";
        _windDial.SetWindState(deg, atm.WindSpeed, atm.WindGustAmplitude);

        _windCalmBtn.SetPressedNoSignal(atm.WindSpeed <= 3.0f);
        _windBreezeBtn.SetPressedNoSignal(atm.WindSpeed > 3.0f && atm.WindSpeed <= 11.0f);
        _windGaleBtn.SetPressedNoSignal(atm.WindSpeed > 11.0f);
    }

    private void QueueResponsiveLayout()
    {
        if (_layoutDeferredQueued || !IsInsideTree()) return;
        _layoutDeferredQueued = true;
        Callable.From(RunDeferredResponsiveLayout).CallDeferred();
    }

    private void RunDeferredResponsiveLayout()
    {
        _layoutDeferredQueued = false;
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        if (!IsInsideTree() || _windCard == null || _bottomCenterAnchor == null || _bottomRightAnchor == null || _topCenterAnchor == null || _cinemaStripCard == null)
            return;

        var vp = GetViewport();
        float vpW = vp != null ? vp.GetVisibleRect().Size.X : 1600f;
        if (vpW < 320f) vpW = 1600f;

        float eased = 1f - Mathf.Pow(1f - Mathf.Clamp(_drawerShiftT, 0f, 1f), 3f);
        float drawerReserve = eased * DrawerShiftWidth;
        float availW = MathF.Max(320f, vpW - drawerReserve);
        float rightEdgeFromVpRight = -(EdgeMargin + drawerReserve);

        // 0. Top-Left Cinema Mood & Camera Lens Strip
        Vector2 cinemaMin = _cinemaStripCard.GetCombinedMinimumSize();
        float cinemaW = MathF.Max(260f, cinemaMin.X);
        float cinemaH = MathF.Max(34f, cinemaMin.Y);
        _cinemaStripCard.OffsetLeft = EdgeMargin;
        _cinemaStripCard.OffsetRight = EdgeMargin + cinemaW;
        _cinemaStripCard.OffsetTop = EdgeMargin;
        _cinemaStripCard.OffsetBottom = EdgeMargin + cinemaH;

        // 1. Top-Right Wind Dial Card hugs right edge of available viewport left of F1 drawer
        Vector2 windMin = _windCard.GetCombinedMinimumSize();
        float windW = MathF.Max(136f, windMin.X);
        float windH = MathF.Max(140f, windMin.Y);
        _windCard.OffsetRight = rightEdgeFromVpRight;
        _windCard.OffsetLeft = rightEdgeFromVpRight - windW;
        _windCard.OffsetTop = EdgeMargin;
        _windCard.OffsetBottom = EdgeMargin + windH;

        // 2. Top-Center Rewind Bar & Toast centered inside remaining viewport, clamped clear of BOTH Top-Left Cinema Strip & Top-Right Wind Dial
        Vector2 topCenterMin = _topCenterAnchor.GetCombinedMinimumSize();
        float topCenterW = MathF.Max(304f, topCenterMin.X);
        float cinemaRightX = EdgeMargin + cinemaW;
        float windLeftX = availW - EdgeMargin - windW;
        float minTopCenterX = cinemaRightX + 16f + topCenterW * 0.5f;
        float maxTopCenterX = windLeftX - 16f - topCenterW * 0.5f;

        float topCenterX;
        float topCenterY;
        if (minTopCenterX <= maxTopCenterX)
        {
            topCenterX = Math.Clamp(availW * 0.5f, minTopCenterX, maxTopCenterX);
            topCenterY = EdgeMargin;
        }
        else
        {
            topCenterX = MathF.Max(EdgeMargin + topCenterW * 0.5f, MathF.Min(availW * 0.5f, maxTopCenterX));
            topCenterY = EdgeMargin + cinemaH + 8f;
        }
        _topCenterAnchor.OffsetLeft = topCenterX - topCenterW * 0.5f;
        _topCenterAnchor.OffsetRight = topCenterX + topCenterW * 0.5f;
        _topCenterAnchor.OffsetTop = topCenterY;
        _topCenterAnchor.OffsetBottom = topCenterY + topCenterMin.Y;

        // 3. Bottom-Center Build/Tools Dock + Bottom-Right Slow-Mo Pill with guaranteed >= 16px separation
        Vector2 dockMin = _dockPanel.GetCombinedMinimumSize();
        Vector2 dockAnchorMin = _bottomCenterAnchor.GetCombinedMinimumSize();
        Vector2 pillMin = _bottomRightPillPanel.GetCombinedMinimumSize();
        Vector2 brAnchorMin = _bottomRightAnchor.GetCombinedMinimumSize();

        float dockW = MathF.Max(360f, dockMin.X);
        float dockH = MathF.Max(78f, dockMin.Y);
        float dockAnchorW = MathF.Max(dockW, dockAnchorMin.X);
        float dockAnchorH = MathF.Max(dockH, dockAnchorMin.Y);
        float pillW = MathF.Max(156f, pillMin.X);
        float brAnchorW = MathF.Max(pillW, brAnchorMin.X);
        float brAnchorH = MathF.Max(36f, brAnchorMin.Y);

        const float minGap = 16f;
        float pillLeftX = availW - EdgeMargin - pillW;
        float maxDockWidthSideBySide = pillLeftX - minGap - EdgeMargin;

        if (dockW <= maxDockWidthSideBySide)
        {
            // Center dock within remaining canvas (viewportWidth - drawerReserve), clamped >= 16px clear of Slow-Mo pill
            float idealDockLeft = (availW - dockW) * 0.5f;
            float clampedDockLeft = MathF.Max(EdgeMargin, MathF.Min(idealDockLeft, pillLeftX - minGap - dockW));
            float dockCenterX = clampedDockLeft + dockW * 0.5f;

            _bottomCenterAnchor.OffsetLeft = dockCenterX - dockAnchorW * 0.5f;
            _bottomCenterAnchor.OffsetRight = dockCenterX + dockAnchorW * 0.5f;
            _bottomCenterAnchor.OffsetBottom = -EdgeMargin;
            _bottomCenterAnchor.OffsetTop = -EdgeMargin - dockAnchorH;

            _bottomRightAnchor.OffsetRight = rightEdgeFromVpRight;
            _bottomRightAnchor.OffsetLeft = rightEdgeFromVpRight - brAnchorW;
            _bottomRightAnchor.OffsetBottom = -EdgeMargin;
            _bottomRightAnchor.OffsetTop = -EdgeMargin - brAnchorH;
        }
        else
        {
            // Narrow available width fallback: center dock at bottom and cleanly stack Slow-Mo pill above dock right edge
            float dockCenterX = MathF.Max(EdgeMargin + dockW * 0.5f, availW * 0.5f);
            _bottomCenterAnchor.OffsetLeft = dockCenterX - dockAnchorW * 0.5f;
            _bottomCenterAnchor.OffsetRight = dockCenterX + dockAnchorW * 0.5f;
            _bottomCenterAnchor.OffsetBottom = -EdgeMargin;
            _bottomCenterAnchor.OffsetTop = -EdgeMargin - dockAnchorH;

            float liftedBottom = -(EdgeMargin + dockH + 10f);
            _bottomRightAnchor.OffsetRight = rightEdgeFromVpRight;
            _bottomRightAnchor.OffsetLeft = rightEdgeFromVpRight - brAnchorW;
            _bottomRightAnchor.OffsetBottom = liftedBottom;
            _bottomRightAnchor.OffsetTop = liftedBottom - brAnchorH;
        }
    }

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _toastLabel.Text = message;
        _toastTimer = 0f;
        _toastDuration = 2.6f;
        _toastActive = true;
        _toastPanel.Visible = true;
        _toastPanel.Modulate = new Color(1f, 1f, 1f, 0f);
        QueueResponsiveLayout();
    }

    private void UpdateToast(float unscaledDt)
    {
        if (!_toastActive) return;

        _toastTimer += unscaledDt;
        const float fadeIn = 0.14f;
        const float fadeOut = 0.45f;

        float alpha;
        if (_toastTimer < fadeIn)
            alpha = _toastTimer / fadeIn;
        else if (_toastTimer < _toastDuration - fadeOut)
            alpha = 1f;
        else if (_toastTimer < _toastDuration)
            alpha = 1f - (_toastTimer - (_toastDuration - fadeOut)) / fadeOut;
        else
        {
            _toastActive = false;
            _toastPanel.Visible = false;
            return;
        }

        _toastPanel.Modulate = new Color(1f, 1f, 1f, Mathf.Clamp(alpha, 0f, 1f));
    }

    private bool CloseAllPopovers()
    {
        bool closedAny = _helpPopover.Visible || _utilityPopover.Visible || _saveBpPopover.Visible || _arenaPopover.Visible;
        _helpPopover.Visible = false;
        _utilityPopover.Visible = false;
        _saveBpPopover.Visible = false;
        _arenaPopover.Visible = false;
        _helpBtn.SetPressedNoSignal(false);
        _utilityBtn.SetPressedNoSignal(false);
        if (closedAny) QueueResponsiveLayout();
        return closedAny;
    }

    private void ClosePrebuiltPopovers()
    {
        bool closed = _saveBpPopover.Visible || _arenaPopover.Visible;
        _saveBpPopover.Visible = false;
        _arenaPopover.Visible = false;
        if (closed) QueueResponsiveLayout();
    }

    private static string FormatDisplayName(string raw)
    {
        var words = raw.Replace('_', ' ').Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Select(w =>
            char.ToUpper(w[0], CultureInfo.InvariantCulture) + (w.Length > 1 ? w[1..] : "")));
    }

    private void BuildVehicleDriveTooltipPanel()
    {
        _vehicleTooltipPanel = new PanelContainer
        {
            Name = "VehicleDriveTooltipPanel",
            Visible = false,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        var panelStyle = UiThemeFactory.CreateGlassPanelStyle(
            new Color(0.08f, 0.10f, 0.13f, 0.90f),
            12,
            16,
            8,
            withShadow: true);
        panelStyle.BorderWidthLeft = 1;
        panelStyle.BorderWidthRight = 1;
        panelStyle.BorderWidthTop = 1;
        panelStyle.BorderWidthBottom = 1;
        panelStyle.BorderColor = new Color(0.20f, 0.92f, 0.60f, 0.62f);
        _vehicleTooltipPanel.AddThemeStyleboxOverride("panel", panelStyle);

        var vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 3);
        _vehicleTooltipPanel.AddChild(vbox);

        var topRow = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        topRow.AddThemeConstantOverride("separation", 12);
        vbox.AddChild(topRow);

        _vehicleHeaderLabel = new Label
        {
            Text = "DRIVING: RED SPORT SEDAN  ·  0 km/h",
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _vehicleHeaderLabel.AddThemeFontSizeOverride("font_size", 12);
        _vehicleHeaderLabel.AddThemeColorOverride("font_color", new Color(0.95f, 0.98f, 1.00f, 1.0f));
        topRow.AddChild(_vehicleHeaderLabel);

        _vehicleCamBadgeLabel = new Label
        {
            Text = "[VIEW: SANDBOX CAM]",
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _vehicleCamBadgeLabel.AddThemeFontSizeOverride("font_size", 11);
        _vehicleCamBadgeLabel.AddThemeColorOverride("font_color", new Color(0.28f, 0.96f, 0.68f, 1.0f));
        topRow.AddChild(_vehicleCamBadgeLabel);

        _vehicleHintsLabel = new Label
        {
            Text = "[WASD] Drive & Steer   ·   [SHIFT] Boost   ·   [SPACE] Handbrake   ·   [R] 3rd-Person Cam (F5)   ·   [ESC / RMB] Exit",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _vehicleHintsLabel.AddThemeFontSizeOverride("font_size", 11);
        _vehicleHintsLabel.AddThemeColorOverride("font_color", new Color(0.76f, 0.84f, 0.90f, 0.96f));
        vbox.AddChild(_vehicleHintsLabel);

        _bottomCenterAnchor.AddChild(_vehicleTooltipPanel);
    }

    private void OnVehicleDriveStateChanged(
        bool driving,
        VoxelVehicleKind kind,
        VehicleCameraMode camMode,
        float speedKmh)
    {
        if (_vehicleTooltipPanel == null || !IsInstanceValid(_vehicleTooltipPanel))
            return;

        bool wasVisible = _vehicleTooltipPanel.Visible;
        _vehicleTooltipPanel.Visible = driving;

        if (driving)
        {
            string name = DestructionSandbox.Tools.VehicleDriveMath.GetSpec(kind).DisplayName.ToUpperInvariant();
            _vehicleHeaderLabel.Text = $"DRIVING: {name}   ·   {speedKmh:F0} km/h";

            if (camMode == VehicleCameraMode.ThirdPersonFollow)
            {
                _vehicleCamBadgeLabel.Text = "VIEW: 3RD-PERSON FOLLOW (F5)";
                _vehicleCamBadgeLabel.AddThemeColorOverride("font_color", new Color(0.26f, 0.92f, 1.00f, 1.0f));
                _vehicleHintsLabel.Text = "[WASD] Drive & Steer   ·   [SHIFT] Boost   ·   [SPACE] Handbrake   ·   [R] Sandbox View   ·   [ESC / RMB] Exit";
            }
            else
            {
                _vehicleCamBadgeLabel.Text = "VIEW: SANDBOX CAM";
                _vehicleCamBadgeLabel.AddThemeColorOverride("font_color", new Color(0.28f, 0.96f, 0.68f, 1.0f));
                _vehicleHintsLabel.Text = "[WASD] Drive & Steer   ·   [SHIFT] Boost   ·   [SPACE] Handbrake   ·   [R] 3rd-Person Cam (F5)   ·   [ESC / RMB] Exit";
            }
        }

        if (wasVisible != driving)
            QueueResponsiveLayout();
    }

    private static string SanitizeFileName(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        var chars = input.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_')
            .ToArray();
        string cleaned = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}
