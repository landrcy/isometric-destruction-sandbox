using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DestructionSandbox.Core;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.UI;

/// <summary>
/// Collapsible right-side Live Engine Customizer Drawer (toggled via F1).
/// Directly edits SandboxServices.Instance.Catalog in real time across 5 studio tabs
/// with zero .tscn dependencies and a 4Hz live performance telemetry monitor.
/// </summary>
public partial class CustomizerDrawerF1 : CanvasLayer
{
    private const float DrawerWidth = 392f;
    private const float DrawerMargin = 14f;
    private const float TelemetryIntervalSec = 0.25f;

    private static readonly string[] OrderedPieceIds =
    [
        "wall", "window_wall", "curtain_wall", "door_wall",
        "pillar", "floor_slab", "road_deck", "beam",
        "sloped_roof", "stairs", "support_brace", "truss_span",
        "rooftop_hvac"
    ];

    private static readonly int[] BaseplateSizes = [32, 64, 96];

    private Control _root = null!;
    private PanelContainer _drawerPanel = null!;
    private readonly Button[] _tabButtons = new Button[5];
    private readonly Control[] _tabPages = new Control[5];

    // Tab 1: Pieces
    private string _selectedPieceId = "wall";
    private readonly Dictionary<string, Button> _pieceButtons = new(StringComparer.OrdinalIgnoreCase);
    private Label _pieceSpecMetaLabel = null!;
    private readonly List<UiThemeFactory.SliderBinding> _pieceSliders = new();

    // Tab 2: Materials
    private string _selectedMaterialId = "concrete";
    private OptionButton _materialSelector = null!;
    private LineEdit _materialNameEdit = null!;
    private ColorPickerButton _materialColorPicker = null!;
    private Label _materialHexLabel = null!;
    private bool _syncingMaterialMeta;
    private readonly List<UiThemeFactory.SliderBinding> _materialSliders = new();

    // Tab 3: Weapons & Tools
    private CheckButton _c4SequentialToggle = null!;
    private readonly List<UiThemeFactory.SliderBinding> _weaponSliders = new();

    // Tab 4: Elements & Atmosphere
    private readonly Dictionary<LightingPresetKind, Button> _lightingButtons = new();
    private readonly Dictionary<CameraLensMode, Button> _lensButtons = new();
    private readonly Dictionary<int, Button> _plateSizeButtons = new();
    private readonly List<UiThemeFactory.SliderBinding> _atmosphereSliders = new();

    // Tab 5: Graphics & Performance
    private readonly Dictionary<QualityTier, Button> _tierButtons = new();
    private CheckButton _governorToggle = null!;
    private Label _presetBudgetSummary = null!;
    private Label _telFps = null!;
    private Label _telFrameMs = null!;
    private ProgressBar _telFrameBar = null!;
    private Label _telStaticPieces = null!;
    private Label _telActiveShards = null!;
    private Label _telStaticRubble = null!;
    private Label _telWaterParticles = null!;
    private Label _telBurningNodes = null!;
    private Label _telRewindBuffer = null!;
    private Label _telGovernorStatus = null!;

    private bool _isOpen;
    private float _slideT;
    private int _activeTab;
    private float _telemetryAccum;
    private bool _suppressCatalogRefresh;
    private bool _syncingPerfControls;

    private SandboxServices? Services => SandboxServices.Instance;

    public override void _Ready()
    {
        Layer = 20;
        ProcessMode = ProcessModeEnum.Always;

        BuildDrawerTree();

        var svc = Services;
        if (svc != null)
        {
            _selectedPieceId = svc.Catalog.Pieces.ContainsKey(svc.SelectedPieceId) ? svc.SelectedPieceId : "wall";
            _selectedMaterialId = svc.Catalog.Materials.ContainsKey(svc.SelectedMaterialId) ? svc.SelectedMaterialId : "concrete";
            _isOpen = svc.CustomizerOpen;
            _slideT = _isOpen ? 1f : 0f;

            svc.CustomizerVisibilityChanged += OnCustomizerVisibilityChanged;
            svc.HudVisibilityChanged += OnHudVisibilityChanged;
            svc.CatalogChanged += OnExternalCatalogChanged;
            svc.QualityApplied += OnQualityApplied;
            svc.LightingPresetChanged += OnLightingPresetChanged;
            svc.LensModeChanged += OnLensModeChanged;

            _root.Visible = svc.HudVisible;
        }

        RefreshAllControls();
        RefreshTelemetry();
        ApplyDrawerSlide(forceVisibility: true);
    }

    public override void _ExitTree()
    {
        var svc = Services;
        if (svc != null)
        {
            svc.CustomizerVisibilityChanged -= OnCustomizerVisibilityChanged;
            svc.HudVisibilityChanged -= OnHudVisibilityChanged;
            svc.CatalogChanged -= OnExternalCatalogChanged;
            svc.QualityApplied -= OnQualityApplied;
            svc.LightingPresetChanged -= OnLightingPresetChanged;
            svc.LensModeChanged -= OnLensModeChanged;
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        float unscaledDt = Engine.TimeScale > 0.01 ? dt / (float)Engine.TimeScale : dt;
        unscaledDt = Mathf.Clamp(unscaledDt, 0.001f, 0.05f);

        float target = _isOpen ? 1f : 0f;
        if (Mathf.Abs(_slideT - target) > 0.0005f)
        {
            _slideT = Mathf.MoveToward(_slideT, target, unscaledDt * 8.5f);
            ApplyDrawerSlide(forceVisibility: false);
        }

        if (_isOpen && _drawerPanel.Visible)
        {
            _telemetryAccum += unscaledDt;
            if (_telemetryAccum >= TelemetryIntervalSec)
            {
                _telemetryAccum = 0f;
                RefreshTelemetry();
            }
        }
    }

    private void BuildDrawerTree()
    {
        _root = new Control
        {
            Name = "CustomizerRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Theme = UiThemeFactory.GetOrCreateStudioTheme()
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        _drawerPanel = new PanelContainer
        {
            Name = "DrawerPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            OffsetTop = DrawerMargin,
            OffsetBottom = -DrawerMargin,
            CustomMinimumSize = new Vector2(DrawerWidth, 0f)
        };
        var drawerStyle = UiThemeFactory.CreateGlassPanelStyle(UiThemeFactory.GlassDrawer, 12, 12, 12, withShadow: true);
        drawerStyle.BorderColor = UiThemeFactory.BorderHairlineStrong;
        drawerStyle.ShadowSize = 20;
        _drawerPanel.AddThemeStyleboxOverride("panel", drawerStyle);
        _root.AddChild(_drawerPanel);

        var mainVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
        mainVBox.AddThemeConstantOverride("separation", 10);
        _drawerPanel.AddChild(mainVBox);

        // Header
        var headerRow = new HBoxContainer();
        headerRow.AddThemeConstantOverride("separation", 6);
        var titleStack = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleStack.AddThemeConstantOverride("separation", 1);

        var titleLbl = new Label { Text = "ENGINE CUSTOMIZER" };
        titleLbl.AddThemeFontSizeOverride("font_size", 13);
        titleLbl.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

        var subLbl = new Label { Text = "Live Simulation Parameters  ·  F1" };
        subLbl.AddThemeFontSizeOverride("font_size", 10);
        subLbl.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);

        titleStack.AddChild(titleLbl);
        titleStack.AddChild(subLbl);

        var closeBtn = UiThemeFactory.CreatePillButton("×", false, "Close Customizer (F1)", 14, 9, 2);
        closeBtn.Pressed += () => Services?.ToggleCustomizer();

        headerRow.AddChild(titleStack);
        headerRow.AddChild(closeBtn);
        mainVBox.AddChild(headerRow);

        // 5-Tab Segmented Bar
        var tabBar = new HBoxContainer();
        tabBar.AddThemeConstantOverride("separation", 4);
        string[] tabLabels = ["Pieces", "Materials", "Weapons", "Elements", "Perf"];
        string[] tabTips =
        [
            "Fracture & Piece Forge",
            "Material & Stress Studio",
            "Weapon & Tool Lab",
            "Elemental & Atmosphere Studio",
            "Graphics & 30+ FPS Performance"
        ];
        for (int i = 0; i < 5; i++)
        {
            int idx = i;
            var tb = UiThemeFactory.CreatePillButton(tabLabels[i], true, tabTips[i], 11, 6, 5);
            tb.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            tb.Pressed += () => SelectTab(idx);
            _tabButtons[i] = tb;
            tabBar.AddChild(tb);
        }
        mainVBox.AddChild(tabBar);
        mainVBox.AddChild(new HSeparator());

        // Scrollable Content Area
        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto
        };
        mainVBox.AddChild(scroll);

        var pageHolder = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        pageHolder.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(pageHolder);

        _tabPages[0] = BuildPiecesTab();
        _tabPages[1] = BuildMaterialsTab();
        _tabPages[2] = BuildWeaponsTab();
        _tabPages[3] = BuildElementsTab();
        _tabPages[4] = BuildPerformanceTab();

        foreach (var page in _tabPages)
        {
            page.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            pageHolder.AddChild(page);
        }

        mainVBox.AddChild(new HSeparator());

        // Footer: Save Custom Presets + Reset Defaults
        var footerRow = new HBoxContainer();
        footerRow.AddThemeConstantOverride("separation", 8);

        var saveBtn = UiThemeFactory.CreatePillButton("Save Custom Presets", false, "Persist edited catalog to user://custom/", 12, 10, 7);
        saveBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        UiThemeFactory.ApplyAccentButtonStyle(
            saveBtn,
            UiThemeFactory.AccentDraftBlue,
            UiThemeFactory.AccentDraftBlue.Lightened(0.10f),
            Colors.White,
            6, 10, 7);
        saveBtn.Pressed += () =>
        {
            Services?.SaveCustomPresetsToDisk();
            Services?.Audio?.PlayUiClick(1.18f);
        };

        var resetBtn = UiThemeFactory.CreatePillButton("Reset Defaults", false, "Restore factory defaults across all 5 tabs", 12, 10, 7);
        resetBtn.Pressed += ResetCatalogToDefaults;

        footerRow.AddChild(saveBtn);
        footerRow.AddChild(resetBtn);
        mainVBox.AddChild(footerRow);

        SelectTab(0);
    }

    // ------------------------------------------------------------------------
    // Tab 1: Fracture & Piece Forge
    // ------------------------------------------------------------------------
    private Control BuildPiecesTab()
    {
        var page = new VBoxContainer();
        page.AddThemeConstantOverride("separation", 8);

        var selectCard = UiThemeFactory.CreateSectionCard(out var selBody, "Fracture & Piece Forge (13 Pieces)");
        var grid = new GridContainer { Columns = 3 };
        grid.AddThemeConstantOverride("h_separation", 4);
        grid.AddThemeConstantOverride("v_separation", 4);

        var addedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> pieceSequence = OrderedPieceIds;
        if (Services != null)
            pieceSequence = OrderedPieceIds.Concat(Services.Catalog.Pieces.Keys);

        foreach (var pieceId in pieceSequence)
        {
            if (!addedIds.Add(pieceId)) continue;
            string id = pieceId;
            string label = Services?.Catalog.Pieces.TryGetValue(id, out var p) == true ? p.DisplayName : id;
            var btn = UiThemeFactory.CreatePillButton(label, true, $"Edit {label} structural & fracture parameters", 10, 6, 4);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.ClipText = true;
            btn.Pressed += () => SelectPiece(id);
            _pieceButtons[id] = btn;
            grid.AddChild(btn);
        }
        selBody.AddChild(grid);

        _pieceSpecMetaLabel = new Label();
        _pieceSpecMetaLabel.AddThemeFontSizeOverride("font_size", 10);
        _pieceSpecMetaLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        selBody.AddChild(_pieceSpecMetaLabel);
        page.AddChild(selectCard);

        var tuneCard = UiThemeFactory.CreateSectionCard(out var tuneBody, "Piece Structural & Voronoi Parameters");

        void AddPieceSlider(string lbl, double min, double max, double step, Func<PieceSpec, double> get, Action<PieceSpec, double> set, string fmt, string suffix = "")
        {
            var binding = UiThemeFactory.CreateLiveSlider(
                lbl, min, max, step,
                () =>
                {
                    var spec = GetActivePieceSpec();
                    return spec != null ? get(spec) : min;
                },
                v =>
                {
                    var spec = GetActivePieceSpec();
                    if (spec == null) return;
                    set(spec, v);
                    EmitCatalogEdited();
                },
                fmt, suffix);
            _pieceSliders.Add(binding);
            tuneBody.AddChild(binding.Root);
        }

        AddPieceSlider("Fracture Chunk Count", 3, 20, 1, p => p.FractureChunkCount, (p, v) => p.FractureChunkCount = (int)Math.Round(v), "0", " pcs");
        AddPieceSlider("Mass Scale", 0.2, 4.0, 0.05, p => p.MassScale, (p, v) => p.MassScale = (float)v, "0.00", "x");
        AddPieceSlider("Support Bonus", 0.0, 1.0, 0.05, p => p.SupportBonus, (p, v) => p.SupportBonus = (float)v, "+0.00");
        AddPieceSlider("Span Bonus", 0, 4, 1, p => p.SpanBonus, (p, v) => p.SpanBonus = (int)Math.Round(v), "+0", " cells");
        AddPieceSlider("Bevel Width", 0.004, 0.060, 0.002, p => p.BevelWidth, (p, v) => p.BevelWidth = (float)v, "0.000", " m");

        page.AddChild(tuneCard);
        return page;
    }

    // ------------------------------------------------------------------------
    // Tab 2: Material & Stress Studio
    // ------------------------------------------------------------------------
    private Control BuildMaterialsTab()
    {
        var page = new VBoxContainer();
        page.AddThemeConstantOverride("separation", 8);

        var headerCard = UiThemeFactory.CreateSectionCard(out var hdrBody, "Material & Stress Studio");

        var pickerRow = new HBoxContainer();
        pickerRow.AddThemeConstantOverride("separation", 6);

        _materialSelector = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand
        };
        _materialSelector.ItemSelected += OnMaterialDropdownSelected;

        var cloneBtn = UiThemeFactory.CreatePillButton("+ Clone Material", false, "Duplicate current material into a live custom PBR material", 11, 9, 5);
        UiThemeFactory.ApplyAccentButtonStyle(
            cloneBtn,
            UiThemeFactory.AccentDraftBlueSoft,
            UiThemeFactory.AccentDraftBlue,
            UiThemeFactory.InkLight,
            6, 9, 5);
        cloneBtn.Pressed += CloneSelectedMaterial;

        pickerRow.AddChild(_materialSelector);
        pickerRow.AddChild(cloneBtn);
        hdrBody.AddChild(pickerRow);

        var identityRow = new HBoxContainer();
        identityRow.AddThemeConstantOverride("separation", 6);

        _materialNameEdit = new LineEdit
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            PlaceholderText = "Material Display Name"
        };
        _materialNameEdit.TextChanged += OnMaterialNameChanged;

        _materialColorPicker = new ColorPickerButton
        {
            CustomMinimumSize = new Vector2(44f, 26f),
            EditAlpha = false,
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Live PBR Albedo Tint"
        };
        _materialColorPicker.ColorChanged += OnMaterialColorChanged;

        _materialHexLabel = new Label
        {
            CustomMinimumSize = new Vector2(58f, 0f),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _materialHexLabel.AddThemeFontSizeOverride("font_size", 11);
        _materialHexLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);

        identityRow.AddChild(_materialNameEdit);
        identityRow.AddChild(_materialColorPicker);
        identityRow.AddChild(_materialHexLabel);
        hdrBody.AddChild(identityRow);

        page.AddChild(headerCard);

        // Structural Stress Card
        var stressCard = UiThemeFactory.CreateSectionCard(out var stressBody, "Structural Load & Stress");
        void AddMatSlider(VBoxContainer target, string lbl, double min, double max, double step, Func<MaterialSpec, double> get, Action<MaterialSpec, double> set, string fmt, string suffix = "")
        {
            var binding = UiThemeFactory.CreateLiveSlider(
                lbl, min, max, step,
                () =>
                {
                    var m = GetActiveMaterialSpec();
                    return m != null ? get(m) : min;
                },
                v =>
                {
                    var m = GetActiveMaterialSpec();
                    if (m == null) return;
                    set(m, v);
                    EmitCatalogEdited();
                },
                fmt, suffix);
            _materialSliders.Add(binding);
            target.AddChild(binding.Root);
        }

        AddMatSlider(stressBody, "Mass Multiplier", 0.1, 8.0, 0.1, m => m.MassMultiplier, (m, v) => m.MassMultiplier = (float)v, "0.0", "x");
        AddMatSlider(stressBody, "Compression Limit", 1.0, 80.0, 0.5, m => m.CompressionLimit, (m, v) => m.CompressionLimit = (float)v, "0.0");
        AddMatSlider(stressBody, "Tension / Shear Limit", 1.0, 60.0, 0.5, m => m.TensionShearLimit, (m, v) => m.TensionShearLimit = (float)v, "0.0");
        AddMatSlider(stressBody, "Max Cantilever Span", 0, 8, 1, m => m.MaxCantileverSpan, (m, v) => m.MaxCantileverSpan = (int)Math.Round(v), "0", " cells");
        AddMatSlider(stressBody, "Base HP", 5, 600, 5, m => m.BaseHp, (m, v) => m.BaseHp = (float)v, "0");
        page.AddChild(stressCard);

        // Fire & Thermal Card
        var thermalCard = UiThemeFactory.CreateSectionCard(out var thermalBody, "Combustion & Soot");
        AddMatSlider(thermalBody, "Flammability", 0.0, 1.0, 0.02, m => m.Flammability, (m, v) =>
        {
            m.Flammability = (float)v;
            if (m.Flammability > 0.05f)
            {
                if (m.IgnitionHeat > 10f) m.IgnitionHeat = 0.65f;
                if (m.BurnDurationSec <= 0.1f) m.BurnDurationSec = 16.0f;
                if (m.CharRate <= 0.001f) m.CharRate = 0.05f;
            }
        }, "0.00");
        AddMatSlider(thermalBody, "Burn Duration", 0.0, 60.0, 0.5, m => m.BurnDurationSec, (m, v) => m.BurnDurationSec = (float)v, "0.0", " s");
        AddMatSlider(thermalBody, "Soot Susceptibility", 0.0, 1.0, 0.02, m => m.SootSusceptibility, (m, v) => m.SootSusceptibility = (float)v, "0.00");
        page.AddChild(thermalCard);

        // PBR Surface Card
        var pbrCard = UiThemeFactory.CreateSectionCard(out var pbrBody, "PBR Surface Shading");
        AddMatSlider(pbrBody, "Roughness", 0.02, 1.0, 0.02, m => m.Roughness, (m, v) => m.Roughness = (float)v, "0.00");
        AddMatSlider(pbrBody, "Metallic", 0.0, 1.0, 0.02, m => m.Metallic, (m, v) => m.Metallic = (float)v, "0.00");
        page.AddChild(pbrCard);

        return page;
    }

    // ------------------------------------------------------------------------
    // Tab 3: Weapon & Tool Lab
    // ------------------------------------------------------------------------
    private Control BuildWeaponsTab()
    {
        var page = new VBoxContainer();
        page.AddThemeConstantOverride("separation", 8);

        void AddToolSlider(VBoxContainer target, string lbl, double min, double max, double step, Func<ToolPresetCollection, double> get, Action<ToolPresetCollection, double> set, string fmt, string suffix = "")
        {
            var binding = UiThemeFactory.CreateLiveSlider(
                lbl, min, max, step,
                () => Services != null ? get(Services.Catalog.Tools) : min,
                v =>
                {
                    if (Services == null) return;
                    set(Services.Catalog.Tools, v);
                    EmitCatalogEdited();
                },
                fmt, suffix);
            _weaponSliders.Add(binding);
            target.AddChild(binding.Root);
        }

        // Cannon
        var cannonCard = UiThemeFactory.CreateSectionCard(out var cannonBody, "Slingshot Cannon");
        AddToolSlider(cannonBody, "Projectile Mass", 10, 400, 5, t => t.Cannon.ProjectileMass, (t, v) => t.Cannon.ProjectileMass = (float)v, "0", " kg");
        AddToolSlider(cannonBody, "Max Launch Speed", 20, 120, 1, t => t.Cannon.MaxSpeed, (t, v) => t.Cannon.MaxSpeed = (float)v, "0", " m/s");
        AddToolSlider(cannonBody, "Blast Radius", 1.0, 16.0, 0.2, t => t.Cannon.BlastRadius, (t, v) => t.Cannon.BlastRadius = (float)v, "0.0", " m");
        AddToolSlider(cannonBody, "Structural Damage", 25, 800, 10, t => t.Cannon.StructuralDamage, (t, v) => t.Cannon.StructuralDamage = (float)v, "0");
        AddToolSlider(cannonBody, "Cluster Count", 1, 8, 1, t => t.Cannon.ClusterCount, (t, v) => t.Cannon.ClusterCount = (int)Math.Round(v), "0", "x");
        page.AddChild(cannonCard);

        // Remote C4
        var c4Card = UiThemeFactory.CreateSectionCard(out var c4Body, "Remote C4 Charges (2x TNT)");
        AddToolSlider(c4Body, "Blast Radius", 1.5, 12.0, 0.2, t => t.C4.BlastRadius, (t, v) => t.C4.BlastRadius = (float)v, "0.0", " m");
        AddToolSlider(c4Body, "Structural Damage", 100, 1500, 25, t => t.C4.StructuralDamage, (t, v) => t.C4.StructuralDamage = (float)v, "0");
        AddToolSlider(c4Body, "Blast Impulse", 100, 1500, 20, t => t.C4.BlastImpulse, (t, v) => t.C4.BlastImpulse = (float)v, "0");
        AddToolSlider(c4Body, "Sequential Delay", 0.0, 1.0, 0.02, t => t.C4.SequentialDelaySec, (t, v) => t.C4.SequentialDelaySec = (float)v, "0.00", " s");
        _c4SequentialToggle = new CheckButton
        {
            Text = "Sequential Staggered Detonation",
            FocusMode = Control.FocusModeEnum.None
        };
        _c4SequentialToggle.Toggled += on =>
        {
            if (Services == null) return;
            Services.Catalog.Tools.C4.SequentialDetonation = on;
            EmitCatalogEdited();
        };
        c4Body.AddChild(_c4SequentialToggle);
        page.AddChild(c4Card);

        // Wrecking Ball
        var wbCard = UiThemeFactory.CreateSectionCard(out var wbBody, "Overhead Wrecking Ball");
        AddToolSlider(wbBody, "Ball Mass", 150, 2500, 25, t => t.WreckingBall.BallMass, (t, v) => t.WreckingBall.BallMass = (float)v, "0", " kg");
        AddToolSlider(wbBody, "Cable Length", 4.0, 24.0, 0.5, t => t.WreckingBall.CableLength, (t, v) => t.WreckingBall.CableLength = (float)v, "0.0", " m");
        page.AddChild(wbCard);

        // God-Hand
        var ghCard = UiThemeFactory.CreateSectionCard(out var ghBody, "Telekinetic God-Hand");
        AddToolSlider(ghBody, "Max Pull Force", 50, 1000, 10, t => t.GodHand.MaxPullForce, (t, v) => t.GodHand.MaxPullForce = (float)v, "0");
        AddToolSlider(ghBody, "Throw Velocity Scale", 0.5, 3.5, 0.05, t => t.GodHand.ThrowVelocityScale, (t, v) => t.GodHand.ThrowVelocityScale = (float)v, "0.00", "x");
        page.AddChild(ghCard);

        // Water
        var waterCard = UiThemeFactory.CreateSectionCard(out var waterBody, "GPU Hydraulic Water");
        AddToolSlider(waterBody, "Hose Pressure", 6.0, 65.0, 1.0, t => t.Water.HosePressure, (t, v) => t.Water.HosePressure = (float)v, "0.0");
        AddToolSlider(waterBody, "Flood Burst Count", 1000, 25000, 500, t => t.Water.FloodBurstCount, (t, v) => t.Water.FloodBurstCount = (int)Math.Round(v), "0");
        AddToolSlider(waterBody, "Viscosity", 0.0, 0.40, 0.005, t => t.Water.Viscosity, (t, v) => t.Water.Viscosity = (float)v, "0.000");
        AddToolSlider(waterBody, "Surface Tension", 0.0, 0.10, 0.002, t => t.Water.SurfaceTension, (t, v) => t.Water.SurfaceTension = (float)v, "0.000");
        AddToolSlider(waterBody, "Extinguish Rate", 0.2, 6.0, 0.1, t => t.Water.ExtinguishRate, (t, v) => t.Water.ExtinguishRate = (float)v, "0.0");
        AddToolSlider(waterBody, "Steam Rate", 0.0, 4.0, 0.1, t => t.Water.SteamRate, (t, v) => t.Water.SteamRate = (float)v, "0.0");
        page.AddChild(waterCard);

        // Drop-Weight
        var dwCard = UiThemeFactory.CreateSectionCard(out var dwBody, "Heavy Drop-Weight");
        AddToolSlider(dwBody, "Weight Mass", 300, 5000, 50, t => t.DropWeight.Mass, (t, v) => t.DropWeight.Mass = (float)v, "0", " kg");
        AddToolSlider(dwBody, "Drop Height", 8.0, 45.0, 1.0, t => t.DropWeight.DropHeight, (t, v) => t.DropWeight.DropHeight = (float)v, "0", " m");
        page.AddChild(dwCard);

        return page;
    }

    // ------------------------------------------------------------------------
    // Tab 4: Elemental & Atmosphere Studio
    // ------------------------------------------------------------------------
    private Control BuildElementsTab()
    {
        var page = new VBoxContainer();
        page.AddThemeConstantOverride("separation", 8);

        void AddAtmSlider(VBoxContainer target, string lbl, double min, double max, double step, Func<ElementalConfig, double> get, Action<ElementalConfig, double> set, string fmt, string suffix = "")
        {
            var binding = UiThemeFactory.CreateLiveSlider(
                lbl, min, max, step,
                () => Services != null ? get(Services.Catalog.Atmosphere) : min,
                v =>
                {
                    if (Services == null) return;
                    set(Services.Catalog.Atmosphere, v);
                    EmitCatalogEdited();
                },
                fmt, suffix);
            _atmosphereSliders.Add(binding);
            target.AddChild(binding.Root);
        }

        // Cinema Mood & Camera Lens Card
        var cinemaCard = UiThemeFactory.CreateSectionCard(out var cinemaBody, "Cinema Mood & Camera Lens");

        var moodLabel = new Label { Text = "Lighting Preset" };
        moodLabel.AddThemeFontSizeOverride("font_size", 11);
        moodLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        cinemaBody.AddChild(moodLabel);

        var moodRow = new HBoxContainer();
        moodRow.AddThemeConstantOverride("separation", 5);
        (LightingPresetKind Preset, string Label, string Tip)[] moodPresets =
        [
            (LightingPresetKind.DaylightPhotoStudio, "Daylight", "Daylight Photo Studio (AgX natural sun & soft bounce)"),
            (LightingPresetKind.GoldenHourCinematic, "Golden", "Golden Hour Cinematic (low warm key sun & deep shadows)"),
            (LightingPresetKind.DarkHolodeck, "Holodeck", "Dark Holodeck (night sky & vivid cyan hologram grid)")
        ];
        foreach (var (preset, label, tip) in moodPresets)
        {
            var p = preset;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 8, 5);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.ApplyLightingPreset(p);
                Services.Audio?.PlayUiClick(1.10f);
                RefreshCinemaButtons();
                RefreshAtmosphereSliders();
            };
            _lightingButtons[p] = btn;
            moodRow.AddChild(btn);
        }
        cinemaBody.AddChild(moodRow);

        var lensLabel = new Label { Text = "Camera Optics" };
        lensLabel.AddThemeFontSizeOverride("font_size", 11);
        lensLabel.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        cinemaBody.AddChild(lensLabel);

        var lensRow = new HBoxContainer();
        lensRow.AddThemeConstantOverride("separation", 5);
        (CameraLensMode Mode, string Label, string Tip)[] lensModes =
        [
            (CameraLensMode.TelephotoIsometric, "Tele 16°", "Telephoto Isometric perspective (16° FOV cinema depth)"),
            (CameraLensMode.TrueOrthographic, "Ortho", "True Orthographic architectural projection")
        ];
        foreach (var (mode, label, tip) in lensModes)
        {
            var m = mode;
            var btn = UiThemeFactory.CreatePillButton(label, true, tip, 11, 8, 5);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.SetCameraLensMode(m);
                Services.Audio?.PlayUiClick(1.06f);
                RefreshCinemaButtons();
            };
            _lensButtons[m] = btn;
            lensRow.AddChild(btn);
        }
        cinemaBody.AddChild(lensRow);
        page.AddChild(cinemaCard);

        var windCard = UiThemeFactory.CreateSectionCard(out var windBody, "Wind Field");
        AddAtmSlider(windBody, "Wind Speed", 0.0, 25.0, 0.5, a => a.WindSpeed, (a, v) => a.WindSpeed = (float)v, "0.0", " m/s");
        AddAtmSlider(windBody, "Gust Amplitude", 0.0, 10.0, 0.2, a => a.WindGustAmplitude, (a, v) => a.WindGustAmplitude = (float)v, "0.0", " m/s");
        AddAtmSlider(windBody, "Wind Azimuth", 0.0, 360.0, 1.0, a => a.WindDirectionDeg, (a, v) => a.WindDirectionDeg = (float)v, "0", "°");
        page.AddChild(windCard);

        var fireCard = UiThemeFactory.CreateSectionCard(out var fireBody, "Fire, Smoke & Steam Plumes");
        AddAtmSlider(fireBody, "Fire Burn Speed", 0.2, 3.0, 0.05, a => a.FireBurnSpeedScale, (a, v) => a.FireBurnSpeedScale = (float)v, "0.00", "x");
        AddAtmSlider(fireBody, "Heat Spread Radius", 0.8, 8.0, 0.1, a => a.HeatSpreadRadius, (a, v) => a.HeatSpreadRadius = (float)v, "0.0", " m");
        AddAtmSlider(fireBody, "Wind Heat Skew", 0.0, 1.5, 0.05, a => a.WindHeatSkew, (a, v) => a.WindHeatSkew = (float)v, "0.00");
        AddAtmSlider(fireBody, "Curl-Noise Turbulence", 0.0, 3.5, 0.05, a => a.CurlNoiseTurbulence, (a, v) => a.CurlNoiseTurbulence = (float)v, "0.00");
        AddAtmSlider(fireBody, "Smoke Density", 0.0, 2.0, 0.05, a => a.SmokeDensity, (a, v) => a.SmokeDensity = (float)v, "0.00");
        AddAtmSlider(fireBody, "Steam Density", 0.0, 2.0, 0.05, a => a.SteamDensity, (a, v) => a.SteamDensity = (float)v, "0.00");
        page.AddChild(fireCard);

        var lightCard = UiThemeFactory.CreateSectionCard(out var lightBody, "Houdini Studio Lighting");
        AddAtmSlider(lightBody, "Sun Azimuth", 0.0, 360.0, 1.0, a => a.SunAzimuthDeg, (a, v) => a.SunAzimuthDeg = (float)v, "0", "°");
        AddAtmSlider(lightBody, "Sun Elevation", 10.0, 85.0, 1.0, a => a.SunElevationDeg, (a, v) => a.SunElevationDeg = (float)v, "0", "°");
        AddAtmSlider(lightBody, "Studio Exposure", 0.5, 2.0, 0.02, a => a.StudioExposure, (a, v) => a.StudioExposure = (float)v, "0.00");
        AddAtmSlider(lightBody, "Ambient Energy", 0.1, 1.5, 0.02, a => a.AmbientEnergy, (a, v) => a.AmbientEnergy = (float)v, "0.00");
        page.AddChild(lightCard);

        var plateCard = UiThemeFactory.CreateSectionCard(out var plateBody, "Floating Testbed Baseplate");
        var sizeRow = new HBoxContainer();
        sizeRow.AddThemeConstantOverride("separation", 6);
        foreach (int sz in BaseplateSizes)
        {
            int plateSz = sz;
            var btn = UiThemeFactory.CreatePillButton($"{plateSz}m", true, $"Resize floating studio baseplate to {plateSz}m × {plateSz}m", 12, 10, 6);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += () =>
            {
                if (Services == null) return;
                Services.Catalog.Atmosphere.BaseplateSizeMeters = plateSz;
                RefreshPlateSizeButtons();
                EmitCatalogEdited();
            };
            _plateSizeButtons[plateSz] = btn;
            sizeRow.AddChild(btn);
        }
        plateBody.AddChild(sizeRow);
        page.AddChild(plateCard);

        return page;
    }

    // ------------------------------------------------------------------------
    // Tab 5: Graphics & 30+ FPS Performance
    // ------------------------------------------------------------------------
    private Control BuildPerformanceTab()
    {
        var page = new VBoxContainer();
        page.AddThemeConstantOverride("separation", 8);

        var presetCard = UiThemeFactory.CreateSectionCard(out var presetBody, "Graphics & Simulation Quality Tier");
        var tierRow = new HBoxContainer();
        tierRow.AddThemeConstantOverride("separation", 5);

        foreach (QualityTier tier in Enum.GetValues<QualityTier>())
        {
            var t = tier;
            var btn = UiThemeFactory.CreatePillButton(t.ToString(), true, $"Apply {t} quality preset budgets", 11, 8, 6);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += () =>
            {
                Services?.ApplyQualityTier(t);
                RefreshQualityButtons();
                RefreshTelemetry();
            };
            _tierButtons[t] = btn;
            tierRow.AddChild(btn);
        }
        presetBody.AddChild(tierRow);

        _presetBudgetSummary = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _presetBudgetSummary.AddThemeFontSizeOverride("font_size", 10);
        _presetBudgetSummary.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        presetBody.AddChild(_presetBudgetSummary);

        _governorToggle = new CheckButton
        {
            Text = "Auto 33ms Emergency Frame Governor",
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Automatically trims shard, fluid & fire budgets if rolling frame time exceeds 33.3ms (30 FPS floor)"
        };
        _governorToggle.Toggled += on =>
        {
            if (_syncingPerfControls || Services == null) return;
            Services.Governor.AutoGovernorEnabled = on;
            Services.BroadcastQualityBudget();
            RefreshTelemetry();
        };
        presetBody.AddChild(_governorToggle);
        page.AddChild(presetCard);

        // Live 4Hz Telemetry Panel
        var telCard = UiThemeFactory.CreateSectionCard(out var telBody, "Live 4Hz Engine Telemetry");

        var heroRow = new HBoxContainer();
        heroRow.AddThemeConstantOverride("separation", 8);

        _telFps = new Label { Text = "60.0 FPS", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _telFps.AddThemeFontSizeOverride("font_size", 18);
        _telFps.AddThemeColorOverride("font_color", UiThemeFactory.AccentSafeGreen);

        _telFrameMs = new Label { Text = "16.7 ms", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        _telFrameMs.AddThemeFontSizeOverride("font_size", 13);
        _telFrameMs.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

        heroRow.AddChild(_telFps);
        heroRow.AddChild(_telFrameMs);
        telBody.AddChild(heroRow);

        _telFrameBar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 40.0,
            Value = 16.7,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0f, 6f)
        };
        telBody.AddChild(_telFrameBar);

        var budgetHint = new Label { Text = "Target Floor: <= 33.3 ms (30+ FPS)" };
        budgetHint.AddThemeFontSizeOverride("font_size", 10);
        budgetHint.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        telBody.AddChild(budgetHint);
        telBody.AddChild(new HSeparator());

        Label AddMetricRow(string name)
        {
            var row = new HBoxContainer();
            var k = new Label { Text = name, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            k.AddThemeFontSizeOverride("font_size", 11);
            k.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);

            var v = new Label { Text = "0", HorizontalAlignment = HorizontalAlignment.Right };
            v.AddThemeFontSizeOverride("font_size", 11);
            v.AddThemeColorOverride("font_color", UiThemeFactory.InkLight);

            row.AddChild(k);
            row.AddChild(v);
            telBody.AddChild(row);
            return v;
        }

        _telStaticPieces = AddMetricRow("Static Pieces");
        _telActiveShards = AddMetricRow("Active Shards");
        _telStaticRubble = AddMetricRow("Static Rubble");
        _telWaterParticles = AddMetricRow("GPU Water Particles");
        _telBurningNodes = AddMetricRow("Burning Nodes");
        _telRewindBuffer = AddMetricRow("Rewind Buffer");
        _telGovernorStatus = AddMetricRow("Governor Status");

        page.AddChild(telCard);
        return page;
    }

    // ------------------------------------------------------------------------
    // State Synchronization & Actions
    // ------------------------------------------------------------------------
    private void SelectTab(int index)
    {
        _activeTab = Math.Clamp(index, 0, _tabPages.Length - 1);
        for (int i = 0; i < _tabPages.Length; i++)
        {
            _tabPages[i].Visible = i == _activeTab;
            _tabButtons[i].SetPressedNoSignal(i == _activeTab);
        }
        if (_activeTab == 4) RefreshTelemetry();
        Services?.Audio?.PlayUiClick(1.06f + _activeTab * 0.02f);
    }

    private void SelectPiece(string pieceId)
    {
        _selectedPieceId = pieceId;
        RefreshPieceSection();
        Services?.Audio?.PlayUiClick(1.04f);
    }

    private PieceSpec? GetActivePieceSpec()
    {
        var svc = Services;
        if (svc == null) return null;
        return svc.Catalog.Pieces.TryGetValue(_selectedPieceId, out var spec) ? spec : svc.Catalog.Pieces.Values.FirstOrDefault();
    }

    private MaterialSpec? GetActiveMaterialSpec()
    {
        var svc = Services;
        if (svc == null) return null;
        return svc.Catalog.Materials.TryGetValue(_selectedMaterialId, out var spec) ? spec : svc.Catalog.Materials.Values.FirstOrDefault();
    }

    private void OnMaterialDropdownSelected(long index)
    {
        if (index < 0 || index >= _materialSelector.ItemCount) return;
        string id = _materialSelector.GetItemMetadata((int)index).AsString();
        if (!string.IsNullOrEmpty(id))
        {
            _selectedMaterialId = id;
            RefreshMaterialEditorFields();
            Services?.Audio?.PlayUiClick(1.05f);
        }
    }

    private void OnMaterialNameChanged(string newText)
    {
        if (_syncingMaterialMeta) return;
        var mat = GetActiveMaterialSpec();
        if (mat == null) return;
        mat.DisplayName = string.IsNullOrWhiteSpace(newText) ? mat.Id : newText.Trim();
        int selIdx = _materialSelector.Selected;
        if (selIdx >= 0 && selIdx < _materialSelector.ItemCount)
            _materialSelector.SetItemText(selIdx, mat.DisplayName);
        EmitCatalogEdited();
    }

    private void OnMaterialColorChanged(Color color)
    {
        if (_syncingMaterialMeta) return;
        var mat = GetActiveMaterialSpec();
        if (mat == null) return;
        mat.AlbedoHex = UiThemeFactory.ToHexRgb(color);
        _materialHexLabel.Text = mat.AlbedoHex;
        int selIdx = _materialSelector.Selected;
        if (selIdx >= 0 && selIdx < _materialSelector.ItemCount)
            _materialSelector.SetItemIcon(selIdx, UiThemeFactory.BuildSwatchTexture(color, 12));
        EmitCatalogEdited();
    }

    private void CloneSelectedMaterial()
    {
        var svc = Services;
        if (svc == null) return;
        var src = GetActiveMaterialSpec();
        if (src == null) return;

        var clone = src.Clone();
        int n = 1;
        string candidateId;
        do
        {
            candidateId = $"{src.Id}_custom_{n}";
            n++;
        } while (svc.Catalog.Materials.ContainsKey(candidateId));

        clone.Id = candidateId;
        clone.DisplayName = $"{src.DisplayName} Custom {n - 1}";
        svc.Catalog.Materials[clone.Id] = clone;
        _selectedMaterialId = clone.Id;
        svc.SelectedMaterialId = clone.Id;

        RebuildMaterialDropdown();
        RefreshMaterialEditorFields();
        EmitCatalogEdited();
        svc.Audio?.PlayUiClick(1.22f);
    }

    private void ResetCatalogToDefaults()
    {
        var svc = Services;
        if (svc == null) return;

        var defaults = SandboxDataCatalog.CreateDefaults();

        svc.Catalog.Materials.Clear();
        foreach (var kv in defaults.Materials) svc.Catalog.Materials[kv.Key] = kv.Value;

        svc.Catalog.Pieces.Clear();
        foreach (var kv in defaults.Pieces) svc.Catalog.Pieces[kv.Key] = kv.Value;

        svc.Catalog.Props.Clear();
        foreach (var kv in defaults.Props) svc.Catalog.Props[kv.Key] = kv.Value;

        svc.Catalog.QualityPresets.Clear();
        foreach (var kv in defaults.QualityPresets) svc.Catalog.QualityPresets[kv.Key] = kv.Value;

        svc.Catalog.Tools = defaults.Tools;
        svc.Catalog.Atmosphere = defaults.Atmosphere;

        if (!svc.Catalog.Materials.ContainsKey(_selectedMaterialId))
            _selectedMaterialId = "concrete";
        if (!svc.Catalog.Materials.ContainsKey(svc.SelectedMaterialId))
            svc.SelectedMaterialId = "concrete";
        if (!svc.Catalog.Pieces.ContainsKey(_selectedPieceId))
            _selectedPieceId = "wall";

        svc.Governor.AutoGovernorEnabled = true;
        svc.ApplyQualityTier(QualityTier.High);
        svc.ApplyLightingPreset(LightingPresetKind.DaylightPhotoStudio);
        svc.SetCameraLensMode(CameraLensMode.TelephotoIsometric);

        RefreshAllControls();
        EmitCatalogEdited();
        RefreshTelemetry();
        svc.Audio?.PlayUiClick(0.92f);
    }

    private void EmitCatalogEdited()
    {
        var svc = Services;
        if (svc == null) return;
        _suppressCatalogRefresh = true;
        try
        {
            svc.NotifyCatalogEdited();
        }
        finally
        {
            _suppressCatalogRefresh = false;
        }
    }

    private void RefreshAllControls()
    {
        RefreshPieceSection();
        RebuildMaterialDropdown();
        RefreshMaterialEditorFields();
        RefreshWeaponSliders();
        RefreshCinemaButtons();
        RefreshAtmosphereSliders();
        RefreshPlateSizeButtons();
        RefreshQualityButtons();
    }

    private void RefreshCinemaButtons()
    {
        var svc = Services;
        if (svc == null) return;

        var activePreset = svc.Catalog.Atmosphere.LightingPreset;
        foreach (var kv in _lightingButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activePreset);

        var activeLens = svc.Camera?.LensMode ?? svc.Catalog.Atmosphere.LensMode;
        foreach (var kv in _lensButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activeLens);
    }

    private void RefreshPieceSection()
    {
        foreach (var kv in _pieceButtons)
            kv.Value.SetPressedNoSignal(string.Equals(kv.Key, _selectedPieceId, StringComparison.OrdinalIgnoreCase));

        var spec = GetActivePieceSpec();
        if (spec != null)
        {
            string tags = spec.IsVerticalSupport && spec.IsHorizontalBeam ? "Support + Span"
                : spec.IsVerticalSupport ? "Vertical Support"
                : spec.IsHorizontalBeam ? "Horizontal Span"
                : "Rooftop / Accessory";
            if (spec.HasGlassPane) tags += " · Glass Pane";
            _pieceSpecMetaLabel.Text =
                $"{spec.SizeMeters[0].ToString("0.00", CultureInfo.InvariantCulture)}×{spec.SizeMeters[1].ToString("0.00", CultureInfo.InvariantCulture)}×{spec.SizeMeters[2].ToString("0.00", CultureInfo.InvariantCulture)} m  ·  {tags}";
        }

        foreach (var s in _pieceSliders) s.Refresh();
    }

    private void RebuildMaterialDropdown()
    {
        var svc = Services;
        if (svc == null) return;

        _materialSelector.Clear();
        int selectedIndex = 0;
        int idx = 0;
        foreach (var kv in svc.Catalog.Materials)
        {
            var m = kv.Value;
            var swatchColor = UiThemeFactory.ParseHexOrDefault(m.AlbedoHex, Colors.Gray);
            _materialSelector.AddIconItem(UiThemeFactory.BuildSwatchTexture(swatchColor, 12), m.DisplayName, idx);
            _materialSelector.SetItemMetadata(idx, m.Id);
            if (string.Equals(m.Id, _selectedMaterialId, StringComparison.OrdinalIgnoreCase))
                selectedIndex = idx;
            idx++;
        }

        if (_materialSelector.ItemCount > 0)
            _materialSelector.Select(selectedIndex);
    }

    private void RefreshMaterialEditorFields()
    {
        var mat = GetActiveMaterialSpec();
        if (mat == null) return;

        _syncingMaterialMeta = true;
        _materialNameEdit.Text = mat.DisplayName;
        var col = UiThemeFactory.ParseHexOrDefault(mat.AlbedoHex, Colors.Gray);
        _materialColorPicker.Color = col;
        _materialHexLabel.Text = mat.AlbedoHex.ToUpperInvariant();
        _syncingMaterialMeta = false;

        foreach (var s in _materialSliders) s.Refresh();
    }

    private void RefreshWeaponSliders()
    {
        if (Services != null)
            _c4SequentialToggle.SetPressedNoSignal(Services.Catalog.Tools.C4.SequentialDetonation);
        foreach (var s in _weaponSliders) s.Refresh();
    }

    private void RefreshAtmosphereSliders()
    {
        foreach (var s in _atmosphereSliders) s.Refresh();
    }

    private void RefreshPlateSizeButtons()
    {
        int active = Services?.Catalog.Atmosphere.BaseplateSizeMeters ?? 64;
        foreach (var kv in _plateSizeButtons)
            kv.Value.SetPressedNoSignal(kv.Key == active);
    }

    private void RefreshQualityButtons()
    {
        var svc = Services;
        if (svc == null) return;

        var activeTier = svc.Governor.ActiveTier;
        foreach (var kv in _tierButtons)
            kv.Value.SetPressedNoSignal(kv.Key == activeTier);

        _syncingPerfControls = true;
        _governorToggle.SetPressedNoSignal(svc.Governor.AutoGovernorEnabled);
        _syncingPerfControls = false;

        var eff = svc.GetCurrentEffectiveQuality();
        string flags = string.Join(" · ", new[]
        {
            eff.EnableSsao ? "SSAO" : null,
            eff.EnableSsil ? "SSIL" : null,
            eff.EnableTaa ? "TAA" : null,
            eff.WaterFoam ? "Foam" : null,
            eff.WaterCaustics ? "Caustics" : null
        }.Where(x => x != null));

        _presetBudgetSummary.Text =
            $"Caps: {eff.MaxActiveShards} shards · {eff.MaxStaticRubble} rubble · {eff.MaxWaterParticles:N0} water · {eff.ShadowMapSize}px shadows ({eff.ShadowCascades}c)" +
            (string.IsNullOrEmpty(flags) ? "" : $"\nFX: {flags}");
    }

    private void RefreshTelemetry()
    {
        var svc = Services;
        if (svc == null) return;

        var tel = svc.GetTelemetry();
        var eff = svc.GetCurrentEffectiveQuality();

        _telFps.Text = $"{tel.Fps.ToString("0.0", CultureInfo.InvariantCulture)} FPS";
        Color fpsColor = tel.Fps >= 45f
            ? UiThemeFactory.AccentSafeGreen
            : tel.Fps >= 30f
                ? UiThemeFactory.AccentAmber
                : UiThemeFactory.AccentVermilion;
        _telFps.AddThemeColorOverride("font_color", fpsColor);

        _telFrameMs.Text = $"{tel.FrameTimeMs.ToString("0.0", CultureInfo.InvariantCulture)} ms";
        _telFrameBar.Value = Math.Clamp(tel.FrameTimeMs, 0.0, 40.0);

        var barFill = new StyleBoxFlat { BgColor = fpsColor };
        barFill.SetCornerRadiusAll(3);
        _telFrameBar.AddThemeStyleboxOverride("fill", barFill);

        _telStaticPieces.Text = $"{tel.StaticPieces:N0}";
        _telActiveShards.Text = $"{tel.ActiveShards:N0} / {eff.MaxActiveShards}";
        _telStaticRubble.Text = $"{tel.StaticRubble:N0} / {eff.MaxStaticRubble}";
        _telWaterParticles.Text = $"{tel.ActiveWaterParticles:N0} / {eff.MaxWaterParticles:N0}";
        _telBurningNodes.Text = $"{tel.BurningNodes:N0}";

        float rewSec = Math.Clamp(svc.TimeRewind?.BufferedSeconds ?? (tel.RewindFramesBuffered / 20.0f), 0f, 15.0f);
        _telRewindBuffer.Text = $"{rewSec.ToString("0.0", CultureInfo.InvariantCulture)}s ({tel.RewindFramesBuffered}f)";

        if (!svc.Governor.AutoGovernorEnabled)
        {
            _telGovernorStatus.Text = "Disabled (Manual)";
            _telGovernorStatus.AddThemeColorOverride("font_color", UiThemeFactory.InkMuted);
        }
        else if (tel.GovernorThrottling)
        {
            _telGovernorStatus.Text = "THROTTLING (33ms Guard)";
            _telGovernorStatus.AddThemeColorOverride("font_color", UiThemeFactory.AccentAmber);
        }
        else
        {
            _telGovernorStatus.Text = $"Nominal ({tel.ActiveTier})";
            _telGovernorStatus.AddThemeColorOverride("font_color", UiThemeFactory.AccentSafeGreen);
        }
    }

    private void OnCustomizerVisibilityChanged(bool open)
    {
        _isOpen = open;
        if (_isOpen)
        {
            _drawerPanel.Visible = true;
            RefreshAllControls();
            RefreshTelemetry();
        }
        ApplyDrawerSlide(forceVisibility: false);
    }

    private void OnHudVisibilityChanged(bool visible)
    {
        _root.Visible = visible;
    }

    private void OnExternalCatalogChanged()
    {
        if (_suppressCatalogRefresh) return;
        RefreshCinemaButtons();
        RefreshAtmosphereSliders();
        RefreshPlateSizeButtons();
        RefreshWeaponSliders();
    }

    private void OnLightingPresetChanged(LightingPresetKind preset)
    {
        RefreshCinemaButtons();
        RefreshAtmosphereSliders();
    }

    private void OnLensModeChanged(CameraLensMode mode)
    {
        RefreshCinemaButtons();
    }

    private void OnQualityApplied(QualityPreset preset, bool throttling)
    {
        RefreshQualityButtons();
        RefreshTelemetry();
    }

    private void ApplyDrawerSlide(bool forceVisibility)
    {
        float eased = 1f - Mathf.Pow(1f - Mathf.Clamp(_slideT, 0f, 1f), 3f);
        float closedX = 24f;
        float openX = -(DrawerWidth + DrawerMargin);
        float leftOffset = Mathf.Lerp(closedX, openX, eased);
        _drawerPanel.OffsetLeft = leftOffset;
        _drawerPanel.OffsetRight = leftOffset + DrawerWidth;

        if (_isOpen || _slideT > 0.01f)
            _drawerPanel.Visible = true;
        else if (forceVisibility || _slideT <= 0.01f)
            _drawerPanel.Visible = false;
    }
}
