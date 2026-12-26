#if TOOLS
using System;
using System.Collections.Generic;
using System.Linq;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Right-hand Godot Editor Dock ("Sandbox Forge") providing the dev-facing half of
/// the Dual-Layer Customizer with 4 authoring tabs sharing SandboxDataCatalog directly
/// with res://data/:
///   1. Fracture &amp; Piece Forge (Blender Voronoi pipeline)
///   2. Material &amp; Stress Studio
///   3. Weapon &amp; Tool Lab
///   4. Elemental &amp; Atmosphere Studio
/// </summary>
[Tool]
public partial class SandboxForgeDock : VBoxContainer
{
    private SandboxForgeStore? _store;
    private BlenderForgeRunner? _blenderRunner;
    private bool _initialized;
    private bool _isBinding;

    // Header / Footer
    private Label? _statusLabel;

    // Tab 1: Fracture & Piece Forge
    private OptionButton? _pieceSelector;
    private readonly List<string> _pieceIds = new();
    private string _selectedPieceId = "wall";
    private Label? _pieceAssetStatusLabel;
    private LineEdit? _pieceDisplayNameEdit;
    private (SpinBox X, SpinBox Y, SpinBox Z) _pieceSizeSpins;
    private SpinBox? _pieceBevelSpin;
    private SpinBox? _pieceChunksSpin;
    private (SpinBox X, SpinBox Y, SpinBox Z) _pieceGrainSpins;
    private (SpinBox X, SpinBox Y, SpinBox Z) _pieceFootprintSpins;
    private SpinBox? _pieceMassScaleSpin;
    private SpinBox? _pieceSupportBonusSpin;
    private SpinBox? _pieceSpanBonusSpin;
    private CheckBox? _pieceHasGlassCheck;
    private CheckBox? _pieceVerticalSupportCheck;
    private CheckBox? _pieceHorizontalBeamCheck;
    private LineEdit? _pieceIntactPathEdit;
    private LineEdit? _pieceFracAPathEdit;
    private LineEdit? _pieceFracBPathEdit;
    private LineEdit? _blenderExeEdit;
    private Button? _rebuildPieceBtn;
    private Button? _rebuildAllBtn;
    private Button? _cancelBlenderBtn;
    private Label? _blenderStateLabel;
    private RichTextLabel? _blenderLog;

    // Tab 2: Material & Stress Studio
    private OptionButton? _matSelector;
    private readonly List<string> _materialIds = new();
    private string _selectedMaterialId = "concrete";
    private LineEdit? _newMatIdEdit;
    private Button? _deleteMatBtn;
    private Button? _resetMatBtn;
    private LineEdit? _matDisplayNameEdit;
    private OptionButton? _matFractureStyleOpt;
    private LineEdit? _matAudioBankEdit;
    private SpinBox? _matDensitySpin;
    private SpinBox? _matMassMultSpin;
    private SpinBox? _matCompressionSpin;
    private SpinBox? _matTensionSpin;
    private SpinBox? _matCantileverSpin;
    private SpinBox? _matBaseHpSpin;
    private SpinBox? _matFractureEnergySpin;
    private SpinBox? _matFlammabilitySpin;
    private SpinBox? _matIgnitionHeatSpin;
    private SpinBox? _matBurnDurationSpin;
    private SpinBox? _matCharRateSpin;
    private SpinBox? _matSootSpin;
    private (ColorPickerButton Picker, LineEdit HexEdit) _matAlbedoRow;
    private SpinBox? _matRoughnessSpin;
    private SpinBox? _matMetallicSpin;
    private SpinBox? _matTransmissionSpin;
    private SpinBox? _matNormalStrengthSpin;

    // Tab 3: Weapon & Tool Lab
    private LineEdit? _toolPresetNameEdit;
    private OptionButton? _toolFilterOpt;
    private readonly List<PanelContainer> _toolSections = new();
    // Cannon
    private SpinBox? _cannonMassSpin;
    private SpinBox? _cannonMinSpeedSpin;
    private SpinBox? _cannonMaxSpeedSpin;
    private SpinBox? _cannonCaliberSpin;
    private SpinBox? _cannonBlastRadiusSpin;
    private SpinBox? _cannonBlastImpulseSpin;
    private SpinBox? _cannonDamageSpin;
    private SpinBox? _cannonClusterSpin;
    // C4
    private SpinBox? _c4BlastRadiusSpin;
    private SpinBox? _c4BlastImpulseSpin;
    private SpinBox? _c4DamageSpin;
    private SpinBox? _c4FireSplashSpin;
    private SpinBox? _c4DelaySpin;
    private CheckBox? _c4SequentialCheck;
    // Wrecking Ball
    private SpinBox? _wbMassSpin;
    private SpinBox? _wbRadiusSpin;
    private SpinBox? _wbCableLenSpin;
    private SpinBox? _wbAnchorHeightSpin;
    private SpinBox? _wbSwingGainSpin;
    private SpinBox? _wbImpactScaleSpin;
    // God-Hand
    private SpinBox? _ghMaxPullSpin;
    private SpinBox? _ghRipChargeSpin;
    private SpinBox? _ghThrowScaleSpin;
    private SpinBox? _ghStiffnessSpin;
    private SpinBox? _ghDampingSpin;
    // Water Tool
    private OptionButton? _waterModeOpt;
    private SpinBox? _waterHosePressureSpin;
    private SpinBox? _waterHoseRateSpin;
    private SpinBox? _waterFloodCountSpin;
    private SpinBox? _waterViscositySpin;
    private SpinBox? _waterTensionSpin;
    private SpinBox? _waterExtinguishSpin;
    private SpinBox? _waterSteamSpin;
    private SpinBox? _waterGlassImpulseSpin;
    private SpinBox? _waterDebrisPushSpin;
    // Drop-Weight
    private SpinBox? _dwMassSpin;
    private SpinBox? _dwHeightSpin;
    private SpinBox? _dwWidthSpin;
    private SpinBox? _dwImpactScaleSpin;

    // Tab 4: Elemental & Atmosphere Studio
    private LineEdit? _atmNameEdit;
    private SpinBox? _atmBaseplateSpin;
    private SpinBox? _atmWindDirSpin;
    private SpinBox? _atmWindSpeedSpin;
    private SpinBox? _atmWindGustAmpSpin;
    private SpinBox? _atmWindGustFreqSpin;
    private SpinBox? _atmFireBurnScaleSpin;
    private SpinBox? _atmHeatRadiusSpin;
    private SpinBox? _atmWindHeatSkewSpin;
    private SpinBox? _atmCurlTurbSpin;
    private SpinBox? _atmSmokeDensitySpin;
    private SpinBox? _atmSteamDensitySpin;
    private SpinBox? _atmWaterViscScaleSpin;
    private SpinBox? _atmWaterTensionScaleSpin;
    private SpinBox? _atmSunAzimuthSpin;
    private SpinBox? _atmSunElevationSpin;
    private SpinBox? _atmExposureSpin;
    private SpinBox? _atmAmbientSpin;

    public override void _Ready()
    {
        if (!Engine.IsEditorHint() || SandboxForgeStore.IsHeadlessEnvironment())
        {
            return;
        }

        InitializeDock();
    }

    internal void InitializeDock()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(310, 0);
        AddThemeConstantOverride("separation", 6);

        _store = new SandboxForgeStore();
        _blenderRunner = new BlenderForgeRunner();
        _blenderRunner.LogLineReceived += OnBlenderLogLine;
        _blenderRunner.RunningStateChanged += OnBlenderRunningChanged;
        _blenderRunner.BuildCompleted += OnBlenderBuildCompleted;

        BuildLayout();
        ReloadAndBindAll();
    }

    public override void _ExitTree()
    {
        Shutdown();
    }

    public void Shutdown()
    {
        if (_blenderRunner != null)
        {
            _blenderRunner.LogLineReceived -= OnBlenderLogLine;
            _blenderRunner.RunningStateChanged -= OnBlenderRunningChanged;
            _blenderRunner.BuildCompleted -= OnBlenderBuildCompleted;
            _blenderRunner.Dispose();
            _blenderRunner = null;
        }
    }

    private void BuildLayout()
    {
        // Top Header Bar
        var headerMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        headerMargin.AddThemeConstantOverride("margin_left", 6);
        headerMargin.AddThemeConstantOverride("margin_right", 6);
        headerMargin.AddThemeConstantOverride("margin_top", 6);
        AddChild(headerMargin);

        var headerRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        headerRow.AddThemeConstantOverride("separation", 6);
        headerMargin.AddChild(headerRow);

        var titleCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        titleCol.AddThemeConstantOverride("separation", 0);
        headerRow.AddChild(titleCol);

        var titleLbl = new Label { Text = "SANDBOX FORGE" };
        titleLbl.AddThemeFontSizeOverride("font_size", 14);
        titleLbl.AddThemeColorOverride("font_color", new Color(0.92f, 0.95f, 1.0f));
        titleCol.AddChild(titleLbl);

        var subLbl = new Label { Text = "res://data/ Authoring Suite" };
        subLbl.AddThemeFontSizeOverride("font_size", 11);
        subLbl.AddThemeColorOverride("font_color", new Color(0.65f, 0.71f, 0.78f));
        titleCol.AddChild(subLbl);

        headerRow.AddChild(ForgeUiBuilder.CreateButton(
            "Reload",
            ReloadAndBindAll,
            "Reload all JSON presets from res://data/"));

        headerRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save All",
            SaveAllPresets,
            "Write all pieces, materials, tools, and atmosphere presets to res://data/"));

        // 4-Tab Authoring Container
        var tabs = new TabContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        AddChild(tabs);

        BuildPiecesTab(ForgeUiBuilder.CreateScrollTab(tabs, "Pieces"));
        BuildMaterialsTab(ForgeUiBuilder.CreateScrollTab(tabs, "Materials"));
        BuildToolsTab(ForgeUiBuilder.CreateScrollTab(tabs, "Tools"));
        BuildAtmosphereTab(ForgeUiBuilder.CreateScrollTab(tabs, "Atmosphere"));

        // Compact Status Footer
        var footerMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        footerMargin.AddThemeConstantOverride("margin_left", 6);
        footerMargin.AddThemeConstantOverride("margin_right", 6);
        footerMargin.AddThemeConstantOverride("margin_bottom", 4);
        AddChild(footerMargin);

        _statusLabel = new Label
        {
            Text = "Ready",
            ClipText = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 11);
        _statusLabel.AddThemeColorOverride("font_color", new Color(0.68f, 0.78f, 0.86f));
        footerMargin.AddChild(_statusLabel);
    }

    // -------------------------------------------------------------------------
    // TAB 1: FRACTURE & PIECE FORGE
    // -------------------------------------------------------------------------
    private void BuildPiecesTab(VBoxContainer root)
    {
        var selectSec = ForgeUiBuilder.CreateSection(root, "Fracture & Piece Forge");
        _pieceSelector = ForgeUiBuilder.AddDropdownRow(selectSec, "Architectural Piece", idx =>
        {
            if (_isBinding || idx < 0 || idx >= _pieceIds.Count) return;
            _selectedPieceId = _pieceIds[idx];
            BindSelectedPiece();
        }, "Select one of the 8 architectural pieces from res://data/pieces/catalog.json");

        _pieceAssetStatusLabel = new Label
        {
            Text = "Mesh Status: checking...",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _pieceAssetStatusLabel.AddThemeFontSizeOverride("font_size", 11);
        selectSec.AddChild(_pieceAssetStatusLabel);

        // Geometry & Blender Fracture Settings
        var geomSec = ForgeUiBuilder.CreateSection(root, "Geometry & Voronoi Fracture");
        _pieceDisplayNameEdit = ForgeUiBuilder.AddTextRow(geomSec, "Display Name", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.DisplayName = val;
        });

        _pieceSizeSpins = ForgeUiBuilder.AddVec3Row(geomSec, "SizeMeters (W / H / D)", 0.05, 20.0, 0.01, " m",
            (axis, val) =>
            {
                if (!_isBinding && TryGetSelectedPiece(out var p)) p.SizeMeters[axis] = val;
            }, "Real-world Godot dimensions in meters (1 unit = 1m)");

        _pieceBevelSpin = ForgeUiBuilder.AddFloatRow(geomSec, "Bevel Width", 0.0, 0.25, 0.002, " m", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.BevelWidth = val;
        }, "Architectural chamfer/bevel width passed to Blender");

        _pieceChunksSpin = ForgeUiBuilder.AddIntRow(geomSec, "Fracture Chunks", 2, 32, "", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.FractureChunkCount = val;
        }, "Voronoi cell count per fractured .glb variant");

        _pieceGrainSpins = ForgeUiBuilder.AddVec3Row(geomSec, "GrainStretch (Voronoi Anisotropy)", 0.1, 5.0, 0.05, "",
            (axis, val) =>
            {
                if (!_isBinding && TryGetSelectedPiece(out var p)) p.GrainStretch[axis] = val;
            }, "Stretches Voronoi fracture cells along X/Y/Z (e.g. tall splinters for pillars/beams)");

        // Structural Metadata
        var structSec = ForgeUiBuilder.CreateSection(root, "Structural Metadata");
        _pieceFootprintSpins = ForgeUiBuilder.AddIntVec3Row(structSec, "Grid Footprint (2m cells)", 1, 8,
            (axis, val) =>
            {
                if (!_isBinding && TryGetSelectedPiece(out var p)) p.GridFootprint[axis] = val;
            });

        _pieceMassScaleSpin = ForgeUiBuilder.AddFloatRow(structSec, "Mass Scale", 0.05, 10.0, 0.05, "x", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.MassScale = val;
        });

        _pieceSupportBonusSpin = ForgeUiBuilder.AddFloatRow(structSec, "Support Bonus", 0.0, 2.0, 0.05, "", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.SupportBonus = val;
        });

        _pieceSpanBonusSpin = ForgeUiBuilder.AddIntRow(structSec, "Span Bonus", 0, 6, " cells", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.SpanBonus = val;
        });

        var flagsRow = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        flagsRow.AddThemeConstantOverride("h_separation", 10);
        structSec.AddChild(flagsRow);

        _pieceVerticalSupportCheck = ForgeUiBuilder.AddCheckRow(flagsRow, "Vertical Support", v =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.IsVerticalSupport = v;
        });
        _pieceVerticalSupportCheck.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;

        _pieceHorizontalBeamCheck = ForgeUiBuilder.AddCheckRow(flagsRow, "Horizontal Beam", v =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.IsHorizontalBeam = v;
        });
        _pieceHorizontalBeamCheck.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;

        _pieceHasGlassCheck = ForgeUiBuilder.AddCheckRow(flagsRow, "Has Glass Pane", v =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p)) p.HasGlassPane = v;
        });
        _pieceHasGlassCheck.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;

        // Asset Paths
        var pathSec = ForgeUiBuilder.CreateSection(root, "Mesh Asset Paths");
        _pieceIntactPathEdit = ForgeUiBuilder.AddTextRow(pathSec, "Intact GLB", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p))
            {
                p.IntactMeshPath = val.Trim();
                UpdatePieceAssetStatus(p);
            }
        });
        _pieceFracAPathEdit = ForgeUiBuilder.AddTextRow(pathSec, "Fracture A", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p))
            {
                EnsureFracturePathsCount(p, 2);
                p.FractureVariantPaths[0] = val.Trim();
                UpdatePieceAssetStatus(p);
            }
        });
        _pieceFracBPathEdit = ForgeUiBuilder.AddTextRow(pathSec, "Fracture B", val =>
        {
            if (!_isBinding && TryGetSelectedPiece(out var p))
            {
                EnsureFracturePathsCount(p, 2);
                p.FractureVariantPaths[1] = val.Trim();
                UpdatePieceAssetStatus(p);
            }
        });

        // Blender Fracture Forge Runner
        var blenderSec = ForgeUiBuilder.CreateSection(root, "Blender Fracture Pipeline");

        _blenderExeEdit = ForgeUiBuilder.AddTextRow(
            blenderSec,
            "Blender Binary",
            _ => { },
            placeholder: "blender",
            tooltip: "Path to Blender executable (defaults to 'blender' on PATH)");
        _blenderExeEdit.Text = "blender";

        var saveRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        saveRow.AddThemeConstantOverride("separation", 6);
        blenderSec.AddChild(saveRow);

        saveRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save catalog.json",
            SavePieceCatalog,
            "Save edits directly to res://data/pieces/catalog.json",
            expand: true));

        saveRow.AddChild(ForgeUiBuilder.CreateButton(
            "Reset Piece",
            ResetSelectedPiece,
            "Restore default parameters for the selected piece"));

        var buildRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        buildRow.AddThemeConstantOverride("separation", 6);
        blenderSec.AddChild(buildRow);

        _rebuildPieceBtn = ForgeUiBuilder.CreateButton(
            "Rebuild Piece in Blender",
            RebuildSelectedPieceInBlender,
            "Saves catalog.json and runs headless Blender for the selected piece",
            expand: true);
        buildRow.AddChild(_rebuildPieceBtn);

        _cancelBlenderBtn = ForgeUiBuilder.CreateButton(
            "Cancel",
            () => _blenderRunner?.Cancel(),
            "Terminate the active headless Blender process");
        _cancelBlenderBtn.Disabled = true;
        buildRow.AddChild(_cancelBlenderBtn);

        _rebuildAllBtn = ForgeUiBuilder.CreateButton(
            "Rebuild All Pieces in Blender",
            RebuildAllPiecesInBlender,
            "Saves catalog.json and runs headless Blender across the full piece library",
            expand: true);
        blenderSec.AddChild(_rebuildAllBtn);

        // Log Header
        var logHeader = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        blenderSec.AddChild(logHeader);

        _blenderStateLabel = new Label
        {
            Text = "Blender Log (Idle)",
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _blenderStateLabel.AddThemeFontSizeOverride("font_size", 11);
        _blenderStateLabel.AddThemeColorOverride("font_color", new Color(0.70f, 0.78f, 0.86f));
        logHeader.AddChild(_blenderStateLabel);

        logHeader.AddChild(ForgeUiBuilder.CreateButton(
            "Clear Log",
            () => _blenderLog?.Clear(),
            "Clear the Blender output log"));

        _blenderLog = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FitContent = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 165)
        };
        _blenderLog.AddThemeFontSizeOverride("normal_font_size", 11);
        var logBg = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.09f, 0.11f, 0.92f),
            BorderColor = new Color(0.24f, 0.28f, 0.34f, 0.8f),
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3,
            CornerRadiusBottomRight = 3,
            ContentMarginLeft = 6,
            ContentMarginRight = 6,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        _blenderLog.AddThemeStyleboxOverride("normal", logBg);
        blenderSec.AddChild(_blenderLog);
    }

    // -------------------------------------------------------------------------
    // TAB 2: MATERIAL & STRESS STUDIO
    // -------------------------------------------------------------------------
    private void BuildMaterialsTab(VBoxContainer root)
    {
        var selSec = ForgeUiBuilder.CreateSection(root, "Material & Stress Studio");
        _matSelector = ForgeUiBuilder.AddDropdownRow(selSec, "Active Material", idx =>
        {
            if (_isBinding || idx < 0 || idx >= _materialIds.Count) return;
            _selectedMaterialId = _materialIds[idx];
            BindSelectedMaterial();
        }, "Select a material from res://data/materials/<id>.json");

        // Add / Clone Custom Material
        var createRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        createRow.AddThemeConstantOverride("separation", 4);
        selSec.AddChild(createRow);

        _newMatIdEdit = new LineEdit
        {
            PlaceholderText = "new_material_id",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Snake-case ID for a new custom material file in res://data/materials/"
        };
        createRow.AddChild(_newMatIdEdit);

        createRow.AddChild(ForgeUiBuilder.CreateButton(
            "+ Clone",
            () => CreateCustomMaterial(cloneCurrent: true),
            "Clone currently selected material to a new res://data/materials/<id>.json"));

        createRow.AddChild(ForgeUiBuilder.CreateButton(
            "+ New",
            () => CreateCustomMaterial(cloneCurrent: false),
            "Create a blank custom material JSON in res://data/materials/<id>.json"));

        // Identity & Fracture
        var idSec = ForgeUiBuilder.CreateSection(root, "Identity & Fracture Archetype");
        _matDisplayNameEdit = ForgeUiBuilder.AddTextRow(idSec, "Display Name", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.DisplayName = v;
        });

        _matFractureStyleOpt = ForgeUiBuilder.AddDropdownRow(idSec, "Fracture Style", idx =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m))
            {
                var styles = Enum.GetValues<FractureArchetype>();
                if (idx >= 0 && idx < styles.Length) m.FractureStyle = styles[idx];
            }
        });
        foreach (var style in Enum.GetValues<FractureArchetype>())
        {
            _matFractureStyleOpt.AddItem(style.ToString());
        }

        _matAudioBankEdit = ForgeUiBuilder.AddTextRow(idSec, "Audio Bank ID", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.AudioBankId = v.Trim();
        }, placeholder: "wood / brick / concrete / steel / glass");

        // Structural & Physics
        var physSec = ForgeUiBuilder.CreateSection(root, "Structural & Stress Limits");
        _matDensitySpin = ForgeUiBuilder.AddFloatRow(physSec, "Density", 100, 25000, 50, " kg/m³", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.Density = v;
        });
        _matMassMultSpin = ForgeUiBuilder.AddFloatRow(physSec, "Mass Multiplier", 0.1, 15.0, 0.1, "x", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.MassMultiplier = v;
        });
        _matCompressionSpin = ForgeUiBuilder.AddFloatRow(physSec, "Compression Limit", 0.5, 200.0, 0.5, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.CompressionLimit = v;
        });
        _matTensionSpin = ForgeUiBuilder.AddFloatRow(physSec, "Tension / Shear Limit", 0.5, 200.0, 0.5, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.TensionShearLimit = v;
        });
        _matCantileverSpin = ForgeUiBuilder.AddIntRow(physSec, "Max Cantilever Span", 0, 12, " cells", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.MaxCantileverSpan = v;
        });
        _matBaseHpSpin = ForgeUiBuilder.AddFloatRow(physSec, "Base HP", 1, 2000, 5, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.BaseHp = v;
        });
        _matFractureEnergySpin = ForgeUiBuilder.AddFloatRow(physSec, "Fracture Energy", 1, 500, 1, " J", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.FractureEnergyThreshold = v;
        });

        // Thermal & Fire
        var thermSec = ForgeUiBuilder.CreateSection(root, "Thermal & Combustion");
        _matFlammabilitySpin = ForgeUiBuilder.AddFloatRow(thermSec, "Flammability", 0.0, 1.0, 0.02, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.Flammability = v;
        });
        _matIgnitionHeatSpin = ForgeUiBuilder.AddFloatRow(thermSec, "Ignition Heat", 0.05, 100.0, 0.05, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.IgnitionHeat = v;
        });
        _matBurnDurationSpin = ForgeUiBuilder.AddFloatRow(thermSec, "Burn Duration", 0.0, 120.0, 0.5, " s", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.BurnDurationSec = v;
        });
        _matCharRateSpin = ForgeUiBuilder.AddFloatRow(thermSec, "Char Rate", 0.0, 1.0, 0.005, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.CharRate = v;
        });
        _matSootSpin = ForgeUiBuilder.AddFloatRow(thermSec, "Soot Susceptibility", 0.0, 1.0, 0.02, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.SootSusceptibility = v;
        });

        // PBR Surface
        var pbrSec = ForgeUiBuilder.CreateSection(root, "PBR Surface");
        _matAlbedoRow = ForgeUiBuilder.AddColorHexRow(pbrSec, "Albedo Tint", hex =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.AlbedoHex = hex;
        });
        _matRoughnessSpin = ForgeUiBuilder.AddFloatRow(pbrSec, "Roughness", 0.0, 1.0, 0.01, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.Roughness = v;
        });
        _matMetallicSpin = ForgeUiBuilder.AddFloatRow(pbrSec, "Metallic", 0.0, 1.0, 0.01, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.Metallic = v;
        });
        _matTransmissionSpin = ForgeUiBuilder.AddFloatRow(pbrSec, "Transmission", 0.0, 1.0, 0.01, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.Transmission = v;
        });
        _matNormalStrengthSpin = ForgeUiBuilder.AddFloatRow(pbrSec, "Normal Strength", 0.0, 2.0, 0.02, "", v =>
        {
            if (!_isBinding && TryGetSelectedMaterial(out var m)) m.NormalStrength = v;
        });

        // Save / Manage Bar
        var actionRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        actionRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(actionRow);

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save Material JSON",
            SaveSelectedMaterial,
            "Write selected material to res://data/materials/<id>.json",
            expand: true));

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save All",
            SaveAllMaterials,
            "Write every material in catalog to res://data/materials/"));

        var secondaryRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        secondaryRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(secondaryRow);

        _resetMatBtn = ForgeUiBuilder.CreateButton(
            "Reset Default",
            ResetSelectedMaterial,
            "Restore built-in default values for this core material",
            expand: true);
        secondaryRow.AddChild(_resetMatBtn);

        _deleteMatBtn = ForgeUiBuilder.CreateButton(
            "Delete Custom",
            DeleteSelectedCustomMaterial,
            "Delete custom material JSON file from res://data/materials/");
        secondaryRow.AddChild(_deleteMatBtn);
    }

    // -------------------------------------------------------------------------
    // TAB 3: WEAPON & TOOL LAB
    // -------------------------------------------------------------------------
    private void BuildToolsTab(VBoxContainer root)
    {
        var headSec = ForgeUiBuilder.CreateSection(root, "Weapon & Tool Lab");
        _toolPresetNameEdit = ForgeUiBuilder.AddTextRow(headSec, "Preset Name", v =>
        {
            if (!_isBinding && _store != null) _store.Catalog.Tools.Name = v;
        });

        _toolFilterOpt = ForgeUiBuilder.AddDropdownRow(headSec, "Show Tool", FilterToolSections);
        _toolFilterOpt.AddItem("All 6 Tools");
        _toolFilterOpt.AddItem("Cannon");
        _toolFilterOpt.AddItem("Remote C4");
        _toolFilterOpt.AddItem("Wrecking Ball");
        _toolFilterOpt.AddItem("God-Hand");
        _toolFilterOpt.AddItem("Water Tool");
        _toolFilterOpt.AddItem("Drop-Weight");

        _toolSections.Clear();

        // 1. Cannon
        var cannonSec = ForgeUiBuilder.CreateSection(root, "Cannon (Slingshot Ballistics)", out var cannonPanel);
        _toolSections.Add(cannonPanel);
        _cannonMassSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Projectile Mass", 1, 2000, 5, " kg",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.ProjectileMass = v; });
        _cannonMinSpeedSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Min Speed", 1, 150, 1, " m/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.MinSpeed = v; });
        _cannonMaxSpeedSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Max Speed", 5, 250, 1, " m/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.MaxSpeed = v; });
        _cannonCaliberSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Caliber Radius", 0.08, 2.0, 0.02, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.CaliberRadius = v; });
        _cannonBlastRadiusSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Blast Radius", 0.5, 25, 0.2, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.BlastRadius = v; });
        _cannonBlastImpulseSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Blast Impulse", 10, 4000, 10, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.BlastImpulse = v; });
        _cannonDamageSpin = ForgeUiBuilder.AddFloatRow(cannonSec, "Structural Damage", 10, 2000, 10, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.StructuralDamage = v; });
        _cannonClusterSpin = ForgeUiBuilder.AddIntRow(cannonSec, "Cluster Count", 1, 12, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Cannon.ClusterCount = v; });

        // 2. Remote C4
        var c4Sec = ForgeUiBuilder.CreateSection(root, "Remote C4 Demolition", out var c4Panel);
        _toolSections.Add(c4Panel);
        _c4BlastRadiusSpin = ForgeUiBuilder.AddFloatRow(c4Sec, "Blast Radius", 1.0, 30.0, 0.2, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.BlastRadius = v; });
        _c4BlastImpulseSpin = ForgeUiBuilder.AddFloatRow(c4Sec, "Blast Impulse", 20, 5000, 10, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.BlastImpulse = v; });
        _c4DamageSpin = ForgeUiBuilder.AddFloatRow(c4Sec, "Structural Damage", 10, 3000, 10, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.StructuralDamage = v; });
        _c4FireSplashSpin = ForgeUiBuilder.AddFloatRow(c4Sec, "Fire Splash Radius", 0.0, 20.0, 0.2, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.FireSplashRadius = v; });
        _c4DelaySpin = ForgeUiBuilder.AddFloatRow(c4Sec, "Sequential Delay", 0.0, 2.0, 0.02, " s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.SequentialDelaySec = v; });
        _c4SequentialCheck = ForgeUiBuilder.AddCheckRow(c4Sec, "Sequential Detonation",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.C4.SequentialDetonation = v; });

        // 3. Wrecking Ball
        var wbSec = ForgeUiBuilder.CreateSection(root, "Wrecking Ball Crane", out var wbPanel);
        _toolSections.Add(wbPanel);
        _wbMassSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Ball Mass", 50, 5000, 25, " kg",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.BallMass = v; });
        _wbRadiusSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Ball Radius", 0.3, 3.0, 0.05, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.BallRadius = v; });
        _wbCableLenSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Cable Length", 3.0, 32.0, 0.5, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.CableLength = v; });
        _wbAnchorHeightSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Anchor Height", 6.0, 45.0, 0.5, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.AnchorHeight = v; });
        _wbSwingGainSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Swing Gain", 2.0, 100.0, 1.0, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.SwingGain = v; });
        _wbImpactScaleSpin = ForgeUiBuilder.AddFloatRow(wbSec, "Impact Damage Scale", 0.2, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.WreckingBall.ImpactDamageScale = v; });

        // 4. God-Hand
        var ghSec = ForgeUiBuilder.CreateSection(root, "God-Hand Telekinesis & Rip", out var ghPanel);
        _toolSections.Add(ghPanel);
        _ghMaxPullSpin = ForgeUiBuilder.AddFloatRow(ghSec, "Max Pull Force", 20, 2000, 10, " N",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.GodHand.MaxPullForce = v; });
        _ghRipChargeSpin = ForgeUiBuilder.AddFloatRow(ghSec, "Rip Charge Rate", 0.1, 6.0, 0.05, "/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.GodHand.RipChargeRate = v; });
        _ghThrowScaleSpin = ForgeUiBuilder.AddFloatRow(ghSec, "Throw Velocity Scale", 0.2, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.GodHand.ThrowVelocityScale = v; });
        _ghStiffnessSpin = ForgeUiBuilder.AddFloatRow(ghSec, "Spring Stiffness", 5, 300, 2, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.GodHand.SpringStiffness = v; });
        _ghDampingSpin = ForgeUiBuilder.AddFloatRow(ghSec, "Spring Damping", 0.5, 60, 0.5, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.GodHand.SpringDamping = v; });

        // 5. Water Tool
        var waterSec = ForgeUiBuilder.CreateSection(root, "Hydraulic Water Tool", out var waterPanel);
        _toolSections.Add(waterPanel);
        _waterModeOpt = ForgeUiBuilder.AddDropdownRow(waterSec, "Default Mode", idx =>
        {
            if (!_isBinding && _store != null)
            {
                var modes = Enum.GetValues<WaterMode>();
                if (idx >= 0 && idx < modes.Length) _store.Catalog.Tools.Water.Mode = modes[idx];
            }
        });
        foreach (var mode in Enum.GetValues<WaterMode>())
        {
            _waterModeOpt.AddItem(mode.ToString());
        }

        _waterHosePressureSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Hose Pressure", 2, 100, 1, " m/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.HosePressure = v; });
        _waterHoseRateSpin = ForgeUiBuilder.AddIntRow(waterSec, "Hose Particles / Sec", 200, 15000, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.HoseParticlesPerSec = v; });
        _waterFloodCountSpin = ForgeUiBuilder.AddIntRow(waterSec, "Flood Burst Count", 500, 40000, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.FloodBurstCount = v; });
        _waterViscositySpin = ForgeUiBuilder.AddFloatRow(waterSec, "Viscosity", 0.0, 1.0, 0.01, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.Viscosity = v; });
        _waterTensionSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Surface Tension", 0.0, 0.5, 0.005, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.SurfaceTension = v; });
        _waterExtinguishSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Extinguish Rate", 0.1, 10.0, 0.1, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.ExtinguishRate = v; });
        _waterSteamSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Steam Rate", 0.1, 10.0, 0.1, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.SteamRate = v; });
        _waterGlassImpulseSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Glass Shatter Impulse", 1.0, 120.0, 1.0, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.GlassShatterImpulse = v; });
        _waterDebrisPushSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Debris Push Force", 1.0, 250.0, 2.0, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.Water.DebrisPushForce = v; });

        // 6. Drop-Weight
        var dwSec = ForgeUiBuilder.CreateSection(root, "Heavy Drop-Weight", out var dwPanel);
        _toolSections.Add(dwPanel);
        _dwMassSpin = ForgeUiBuilder.AddFloatRow(dwSec, "Mass", 100, 10000, 50, " kg",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.DropWeight.Mass = v; });
        _dwHeightSpin = ForgeUiBuilder.AddFloatRow(dwSec, "Drop Height", 4, 60, 1, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.DropWeight.DropHeight = v; });
        _dwWidthSpin = ForgeUiBuilder.AddFloatRow(dwSec, "Width", 0.8, 8.0, 0.1, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.DropWeight.WidthMeters = v; });
        _dwImpactScaleSpin = ForgeUiBuilder.AddFloatRow(dwSec, "Impact Damage Scale", 0.2, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Tools.DropWeight.ImpactDamageScale = v; });

        // Save / Reset Bar
        var actionRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        actionRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(actionRow);

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save default_tools.json",
            SaveToolsPreset,
            "Write tool presets directly to res://data/tools/default_tools.json",
            expand: true));

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Reset Defaults",
            () =>
            {
                if (_store == null) return;
                _store.ResetToolsToDefault();
                BindTools();
                SetStatus("Reset tool presets to built-in defaults (unsaved).");
            }));
    }

    // -------------------------------------------------------------------------
    // TAB 4: ELEMENTAL & ATMOSPHERE STUDIO
    // -------------------------------------------------------------------------
    private void BuildAtmosphereTab(VBoxContainer root)
    {
        var baseSec = ForgeUiBuilder.CreateSection(root, "Studio Preset & Floating Baseplate");
        _atmNameEdit = ForgeUiBuilder.AddTextRow(baseSec, "Preset Name", v =>
        {
            if (!_isBinding && _store != null) _store.Catalog.Atmosphere.Name = v;
        });

        _atmBaseplateSpin = ForgeUiBuilder.AddIntRow(baseSec, "Baseplate Size", 16, 128, " m", v =>
        {
            if (!_isBinding && _store != null) _store.Catalog.Atmosphere.BaseplateSizeMeters = v;
        });

        var plateBtnRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        plateBtnRow.AddThemeConstantOverride("separation", 4);
        baseSec.AddChild(plateBtnRow);
        foreach (int size in new[] { 32, 64, 96 })
        {
            int captured = size;
            plateBtnRow.AddChild(ForgeUiBuilder.CreateButton(
                $"{captured}m Slab",
                () =>
                {
                    if (_store == null) return;
                    _store.Catalog.Atmosphere.BaseplateSizeMeters = captured;
                    _atmBaseplateSpin?.SetValueNoSignal(captured);
                },
                $"Set floating baseplate preset to {captured}x{captured}m",
                expand: true));
        }

        // Wind Curves
        var windSec = ForgeUiBuilder.CreateSection(root, "Wind & Harmonic Gust Curves");
        _atmWindDirSpin = ForgeUiBuilder.AddFloatRow(windSec, "Wind Direction", 0, 360, 1, " °",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WindDirectionDeg = v; });
        _atmWindSpeedSpin = ForgeUiBuilder.AddFloatRow(windSec, "Wind Speed", 0, 35, 0.25, " m/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WindSpeed = v; });
        _atmWindGustAmpSpin = ForgeUiBuilder.AddFloatRow(windSec, "Gust Amplitude", 0, 15, 0.1, " m/s",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WindGustAmplitude = v; });
        _atmWindGustFreqSpin = ForgeUiBuilder.AddFloatRow(windSec, "Gust Frequency", 0.05, 3.0, 0.05, " Hz",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WindGustFreq = v; });

        var windPresets = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        windPresets.AddThemeConstantOverride("separation", 4);
        windSec.AddChild(windPresets);
        windPresets.AddChild(ForgeUiBuilder.CreateButton("Calm", () => ApplyWindPreset(1.2f, 0.3f, 0.2f), expand: true));
        windPresets.AddChild(ForgeUiBuilder.CreateButton("Breeze", () => ApplyWindPreset(5.5f, 2.0f, 0.35f), expand: true));
        windPresets.AddChild(ForgeUiBuilder.CreateButton("Gale", () => ApplyWindPreset(16.5f, 5.5f, 0.75f), expand: true));

        // Fire, Smoke & Steam Curves
        var fireSec = ForgeUiBuilder.CreateSection(root, "Fire, Smoke & Steam Curves");
        _atmFireBurnScaleSpin = ForgeUiBuilder.AddFloatRow(fireSec, "Burn Speed Scale", 0.1, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.FireBurnSpeedScale = v; });
        _atmHeatRadiusSpin = ForgeUiBuilder.AddFloatRow(fireSec, "Heat Spread Radius", 0.5, 12.0, 0.1, " m",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.HeatSpreadRadius = v; });
        _atmWindHeatSkewSpin = ForgeUiBuilder.AddFloatRow(fireSec, "Wind Heat Skew", 0.0, 2.0, 0.05, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WindHeatSkew = v; });
        _atmCurlTurbSpin = ForgeUiBuilder.AddFloatRow(fireSec, "Curl-Noise Turbulence", 0.0, 4.0, 0.05, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.CurlNoiseTurbulence = v; });
        _atmSmokeDensitySpin = ForgeUiBuilder.AddFloatRow(fireSec, "Smoke Density", 0.0, 2.0, 0.05, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.SmokeDensity = v; });
        _atmSteamDensitySpin = ForgeUiBuilder.AddFloatRow(fireSec, "Steam Density", 0.0, 2.0, 0.05, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.SteamDensity = v; });

        // Water Curves
        var waterSec = ForgeUiBuilder.CreateSection(root, "Global Water Fluid Curves");
        _atmWaterViscScaleSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Viscosity Scale", 0.1, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WaterViscosityScale = v; });
        _atmWaterTensionScaleSpin = ForgeUiBuilder.AddFloatRow(waterSec, "Surface Tension Scale", 0.1, 5.0, 0.05, "x",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.WaterSurfaceTensionScale = v; });

        // Studio Lighting
        var lightSec = ForgeUiBuilder.CreateSection(root, "Houdini Studio Lighting");
        _atmSunAzimuthSpin = ForgeUiBuilder.AddFloatRow(lightSec, "Sun Azimuth", 0, 360, 1, " °",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.SunAzimuthDeg = v; });
        _atmSunElevationSpin = ForgeUiBuilder.AddFloatRow(lightSec, "Sun Elevation", 5, 89, 1, " °",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.SunElevationDeg = v; });
        _atmExposureSpin = ForgeUiBuilder.AddFloatRow(lightSec, "Studio Exposure", 0.2, 3.0, 0.05, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.StudioExposure = v; });
        _atmAmbientSpin = ForgeUiBuilder.AddFloatRow(lightSec, "Ambient Energy", 0.0, 2.0, 0.02, "",
            v => { if (!_isBinding && _store != null) _store.Catalog.Atmosphere.AmbientEnergy = v; });

        // Save / Reset Bar
        var actionRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        actionRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(actionRow);

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Save default_atmosphere.json",
            SaveAtmospherePreset,
            "Write elemental and studio atmosphere defaults to res://data/elemental/default_atmosphere.json",
            expand: true));

        actionRow.AddChild(ForgeUiBuilder.CreateButton(
            "Reset Defaults",
            () =>
            {
                if (_store == null) return;
                _store.ResetAtmosphereToDefault();
                BindAtmosphere();
                SetStatus("Reset atmosphere curves to defaults (unsaved).");
            }));
    }

    // -------------------------------------------------------------------------
    // DATA BINDING
    // -------------------------------------------------------------------------
    private void ReloadAndBindAll()
    {
        if (_store == null) return;
        var msg = _store.ReloadFromDisk();
        PopulatePieceSelector();
        PopulateMaterialSelector();
        BindSelectedPiece();
        BindSelectedMaterial();
        BindTools();
        BindAtmosphere();
        SetStatus(msg);
    }

    private void PopulatePieceSelector()
    {
        if (_store == null || _pieceSelector == null) return;
        _isBinding = true;
        try
        {
            _pieceIds.Clear();
            _pieceSelector.Clear();
            foreach (var id in _store.GetOrderedPieceIds())
            {
                _pieceIds.Add(id);
                var p = _store.Catalog.Pieces[id];
                _pieceSelector.AddItem($"{p.DisplayName} ({id})");
            }

            int idx = _pieceIds.FindIndex(id => string.Equals(id, _selectedPieceId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _pieceIds.Count > 0)
            {
                idx = 0;
                _selectedPieceId = _pieceIds[0];
            }
            if (idx >= 0)
            {
                _pieceSelector.Select(idx);
            }
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void BindSelectedPiece()
    {
        if (!TryGetSelectedPiece(out var p)) return;
        _isBinding = true;
        try
        {
            EnsureFracturePathsCount(p, 2);
            if (_pieceDisplayNameEdit != null) _pieceDisplayNameEdit.Text = p.DisplayName;
            _pieceSizeSpins.X.SetValueNoSignal(p.SizeMeters[0]);
            _pieceSizeSpins.Y.SetValueNoSignal(p.SizeMeters[1]);
            _pieceSizeSpins.Z.SetValueNoSignal(p.SizeMeters[2]);
            _pieceBevelSpin?.SetValueNoSignal(p.BevelWidth);
            _pieceChunksSpin?.SetValueNoSignal(p.FractureChunkCount);
            _pieceGrainSpins.X.SetValueNoSignal(p.GrainStretch[0]);
            _pieceGrainSpins.Y.SetValueNoSignal(p.GrainStretch[1]);
            _pieceGrainSpins.Z.SetValueNoSignal(p.GrainStretch[2]);
            _pieceFootprintSpins.X.SetValueNoSignal(p.GridFootprint[0]);
            _pieceFootprintSpins.Y.SetValueNoSignal(p.GridFootprint[1]);
            _pieceFootprintSpins.Z.SetValueNoSignal(p.GridFootprint[2]);
            _pieceMassScaleSpin?.SetValueNoSignal(p.MassScale);
            _pieceSupportBonusSpin?.SetValueNoSignal(p.SupportBonus);
            _pieceSpanBonusSpin?.SetValueNoSignal(p.SpanBonus);
            _pieceHasGlassCheck?.SetPressedNoSignal(p.HasGlassPane);
            _pieceVerticalSupportCheck?.SetPressedNoSignal(p.IsVerticalSupport);
            _pieceHorizontalBeamCheck?.SetPressedNoSignal(p.IsHorizontalBeam);
            if (_pieceIntactPathEdit != null) _pieceIntactPathEdit.Text = p.IntactMeshPath;
            if (_pieceFracAPathEdit != null) _pieceFracAPathEdit.Text = p.FractureVariantPaths[0];
            if (_pieceFracBPathEdit != null) _pieceFracBPathEdit.Text = p.FractureVariantPaths[1];
            UpdatePieceAssetStatus(p);
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void UpdatePieceAssetStatus(PieceSpec piece)
    {
        if (_store == null || _pieceAssetStatusLabel == null) return;

        bool intactOk = _store.ResPathExists(piece.IntactMeshPath);
        int fracFound = piece.FractureVariantPaths.Count(path => _store.ResPathExists(path));
        int fracTotal = piece.FractureVariantPaths.Length;

        _pieceAssetStatusLabel.Text =
            $"Assets: Intact {(intactOk ? "[OK]" : "[Missing]")} | Fractured [{fracFound}/{fracTotal}]";
        _pieceAssetStatusLabel.AddThemeColorOverride("font_color",
            intactOk && fracFound == fracTotal
                ? new Color(0.55f, 0.88f, 0.62f)
                : new Color(0.95f, 0.78f, 0.45f));
    }

    private void PopulateMaterialSelector()
    {
        if (_store == null || _matSelector == null) return;
        _isBinding = true;
        try
        {
            _materialIds.Clear();
            _matSelector.Clear();
            foreach (var id in _store.GetOrderedMaterialIds())
            {
                _materialIds.Add(id);
                var m = _store.Catalog.Materials[id];
                var tag = SandboxForgeStore.CoreMaterialIds.Contains(id) ? "" : " [custom]";
                _matSelector.AddItem($"{m.DisplayName} ({id}){tag}");
            }

            int idx = _materialIds.FindIndex(id => string.Equals(id, _selectedMaterialId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && _materialIds.Count > 0)
            {
                idx = 0;
                _selectedMaterialId = _materialIds[0];
            }
            if (idx >= 0)
            {
                _matSelector.Select(idx);
            }
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void BindSelectedMaterial()
    {
        if (!TryGetSelectedMaterial(out var m)) return;
        _isBinding = true;
        try
        {
            bool isCore = SandboxForgeStore.CoreMaterialIds.Contains(m.Id);
            if (_deleteMatBtn != null) _deleteMatBtn.Disabled = isCore;
            if (_resetMatBtn != null) _resetMatBtn.Disabled = !isCore;

            if (_matDisplayNameEdit != null) _matDisplayNameEdit.Text = m.DisplayName;
            if (_matFractureStyleOpt != null)
            {
                var styles = Enum.GetValues<FractureArchetype>();
                int styleIdx = Array.IndexOf(styles, m.FractureStyle);
                if (styleIdx >= 0) _matFractureStyleOpt.Select(styleIdx);
            }
            if (_matAudioBankEdit != null) _matAudioBankEdit.Text = m.AudioBankId;

            _matDensitySpin?.SetValueNoSignal(m.Density);
            _matMassMultSpin?.SetValueNoSignal(m.MassMultiplier);
            _matCompressionSpin?.SetValueNoSignal(m.CompressionLimit);
            _matTensionSpin?.SetValueNoSignal(m.TensionShearLimit);
            _matCantileverSpin?.SetValueNoSignal(m.MaxCantileverSpan);
            _matBaseHpSpin?.SetValueNoSignal(m.BaseHp);
            _matFractureEnergySpin?.SetValueNoSignal(m.FractureEnergyThreshold);

            _matFlammabilitySpin?.SetValueNoSignal(m.Flammability);
            _matIgnitionHeatSpin?.SetValueNoSignal(m.IgnitionHeat);
            _matBurnDurationSpin?.SetValueNoSignal(m.BurnDurationSec);
            _matCharRateSpin?.SetValueNoSignal(m.CharRate);
            _matSootSpin?.SetValueNoSignal(m.SootSusceptibility);

            var color = Color.HtmlIsValid(m.AlbedoHex) ? Color.FromHtml(m.AlbedoHex) : new Color(0.62f, 0.64f, 0.67f);
            _matAlbedoRow.Picker.Color = color;
            _matAlbedoRow.HexEdit.Text = "#" + color.ToHtml(false).ToUpperInvariant();

            _matRoughnessSpin?.SetValueNoSignal(m.Roughness);
            _matMetallicSpin?.SetValueNoSignal(m.Metallic);
            _matTransmissionSpin?.SetValueNoSignal(m.Transmission);
            _matNormalStrengthSpin?.SetValueNoSignal(m.NormalStrength);
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void BindTools()
    {
        if (_store == null) return;
        _isBinding = true;
        try
        {
            var t = _store.Catalog.Tools;
            if (_toolPresetNameEdit != null) _toolPresetNameEdit.Text = t.Name;

            _cannonMassSpin?.SetValueNoSignal(t.Cannon.ProjectileMass);
            _cannonMinSpeedSpin?.SetValueNoSignal(t.Cannon.MinSpeed);
            _cannonMaxSpeedSpin?.SetValueNoSignal(t.Cannon.MaxSpeed);
            _cannonCaliberSpin?.SetValueNoSignal(t.Cannon.CaliberRadius);
            _cannonBlastRadiusSpin?.SetValueNoSignal(t.Cannon.BlastRadius);
            _cannonBlastImpulseSpin?.SetValueNoSignal(t.Cannon.BlastImpulse);
            _cannonDamageSpin?.SetValueNoSignal(t.Cannon.StructuralDamage);
            _cannonClusterSpin?.SetValueNoSignal(t.Cannon.ClusterCount);

            _c4BlastRadiusSpin?.SetValueNoSignal(t.C4.BlastRadius);
            _c4BlastImpulseSpin?.SetValueNoSignal(t.C4.BlastImpulse);
            _c4DamageSpin?.SetValueNoSignal(t.C4.StructuralDamage);
            _c4FireSplashSpin?.SetValueNoSignal(t.C4.FireSplashRadius);
            _c4DelaySpin?.SetValueNoSignal(t.C4.SequentialDelaySec);
            _c4SequentialCheck?.SetPressedNoSignal(t.C4.SequentialDetonation);

            _wbMassSpin?.SetValueNoSignal(t.WreckingBall.BallMass);
            _wbRadiusSpin?.SetValueNoSignal(t.WreckingBall.BallRadius);
            _wbCableLenSpin?.SetValueNoSignal(t.WreckingBall.CableLength);
            _wbAnchorHeightSpin?.SetValueNoSignal(t.WreckingBall.AnchorHeight);
            _wbSwingGainSpin?.SetValueNoSignal(t.WreckingBall.SwingGain);
            _wbImpactScaleSpin?.SetValueNoSignal(t.WreckingBall.ImpactDamageScale);

            _ghMaxPullSpin?.SetValueNoSignal(t.GodHand.MaxPullForce);
            _ghRipChargeSpin?.SetValueNoSignal(t.GodHand.RipChargeRate);
            _ghThrowScaleSpin?.SetValueNoSignal(t.GodHand.ThrowVelocityScale);
            _ghStiffnessSpin?.SetValueNoSignal(t.GodHand.SpringStiffness);
            _ghDampingSpin?.SetValueNoSignal(t.GodHand.SpringDamping);

            if (_waterModeOpt != null)
            {
                var modes = Enum.GetValues<WaterMode>();
                int modeIdx = Array.IndexOf(modes, t.Water.Mode);
                if (modeIdx >= 0) _waterModeOpt.Select(modeIdx);
            }
            _waterHosePressureSpin?.SetValueNoSignal(t.Water.HosePressure);
            _waterHoseRateSpin?.SetValueNoSignal(t.Water.HoseParticlesPerSec);
            _waterFloodCountSpin?.SetValueNoSignal(t.Water.FloodBurstCount);
            _waterViscositySpin?.SetValueNoSignal(t.Water.Viscosity);
            _waterTensionSpin?.SetValueNoSignal(t.Water.SurfaceTension);
            _waterExtinguishSpin?.SetValueNoSignal(t.Water.ExtinguishRate);
            _waterSteamSpin?.SetValueNoSignal(t.Water.SteamRate);
            _waterGlassImpulseSpin?.SetValueNoSignal(t.Water.GlassShatterImpulse);
            _waterDebrisPushSpin?.SetValueNoSignal(t.Water.DebrisPushForce);

            _dwMassSpin?.SetValueNoSignal(t.DropWeight.Mass);
            _dwHeightSpin?.SetValueNoSignal(t.DropWeight.DropHeight);
            _dwWidthSpin?.SetValueNoSignal(t.DropWeight.WidthMeters);
            _dwImpactScaleSpin?.SetValueNoSignal(t.DropWeight.ImpactDamageScale);
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void BindAtmosphere()
    {
        if (_store == null) return;
        _isBinding = true;
        try
        {
            var a = _store.Catalog.Atmosphere;
            if (_atmNameEdit != null) _atmNameEdit.Text = a.Name;
            _atmBaseplateSpin?.SetValueNoSignal(a.BaseplateSizeMeters);
            _atmWindDirSpin?.SetValueNoSignal(a.WindDirectionDeg);
            _atmWindSpeedSpin?.SetValueNoSignal(a.WindSpeed);
            _atmWindGustAmpSpin?.SetValueNoSignal(a.WindGustAmplitude);
            _atmWindGustFreqSpin?.SetValueNoSignal(a.WindGustFreq);
            _atmFireBurnScaleSpin?.SetValueNoSignal(a.FireBurnSpeedScale);
            _atmHeatRadiusSpin?.SetValueNoSignal(a.HeatSpreadRadius);
            _atmWindHeatSkewSpin?.SetValueNoSignal(a.WindHeatSkew);
            _atmCurlTurbSpin?.SetValueNoSignal(a.CurlNoiseTurbulence);
            _atmSmokeDensitySpin?.SetValueNoSignal(a.SmokeDensity);
            _atmSteamDensitySpin?.SetValueNoSignal(a.SteamDensity);
            _atmWaterViscScaleSpin?.SetValueNoSignal(a.WaterViscosityScale);
            _atmWaterTensionScaleSpin?.SetValueNoSignal(a.WaterSurfaceTensionScale);
            _atmSunAzimuthSpin?.SetValueNoSignal(a.SunAzimuthDeg);
            _atmSunElevationSpin?.SetValueNoSignal(a.SunElevationDeg);
            _atmExposureSpin?.SetValueNoSignal(a.StudioExposure);
            _atmAmbientSpin?.SetValueNoSignal(a.AmbientEnergy);
        }
        finally
        {
            _isBinding = false;
        }
    }

    // -------------------------------------------------------------------------
    // ACTIONS
    // -------------------------------------------------------------------------
    private void SavePieceCatalog()
    {
        if (_store == null) return;
        try
        {
            var msg = _store.SavePiecesCatalog();
            PopulatePieceSelector();
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed saving catalog.json: {ex.Message}", isError: true);
        }
    }

    private void ResetSelectedPiece()
    {
        if (_store == null) return;
        if (_store.ResetPieceToDefault(_selectedPieceId))
        {
            BindSelectedPiece();
            PopulatePieceSelector();
            SetStatus($"Reset '{_selectedPieceId}' to default parameters (unsaved).");
        }
        else
        {
            SetStatus($"No built-in default found for '{_selectedPieceId}'.", isError: true);
        }
    }

    private void RebuildSelectedPieceInBlender()
    {
        if (_store == null || _blenderRunner == null) return;
        if (!TryGetSelectedPiece(out var piece))
        {
            SetStatus("No architectural piece selected.", isError: true);
            return;
        }

        try
        {
            var saveMsg = _store.SavePiecesCatalog(triggerScan: false);
            AppendLogLine($"[SandboxForge] {saveMsg}", isError: false);
        }
        catch (Exception ex)
        {
            AppendLogLine($"[ERROR] Could not save catalog.json before rebuild: {ex.Message}", isError: true);
            SetStatus("Aborted Blender rebuild (catalog save failed).", isError: true);
            return;
        }

        var exe = _blenderExeEdit?.Text ?? "blender";
        if (_blenderRunner.StartRebuildPiece(exe, _store.ProjectRoot, piece))
        {
            SetStatus($"Rebuilding '{piece.Id}' in Blender...");
        }
    }

    private void RebuildAllPiecesInBlender()
    {
        if (_store == null || _blenderRunner == null) return;

        try
        {
            var saveMsg = _store.SavePiecesCatalog(triggerScan: false);
            AppendLogLine($"[SandboxForge] {saveMsg}", isError: false);
        }
        catch (Exception ex)
        {
            AppendLogLine($"[ERROR] Could not save catalog.json before rebuild: {ex.Message}", isError: true);
            SetStatus("Aborted Blender rebuild (catalog save failed).", isError: true);
            return;
        }

        var exe = _blenderExeEdit?.Text ?? "blender";
        if (_blenderRunner.StartRebuildAll(exe, _store.ProjectRoot))
        {
            SetStatus("Rebuilding all architectural pieces in Blender...");
        }
    }

    private void CreateCustomMaterial(bool cloneCurrent)
    {
        if (_store == null || _newMatIdEdit == null) return;

        MaterialSpec? source = cloneCurrent && TryGetSelectedMaterial(out var cur) ? cur : null;
        var (ok, result) = _store.CreateMaterial(_newMatIdEdit.Text, source);
        if (!ok)
        {
            SetStatus(result, isError: true);
            return;
        }

        _newMatIdEdit.Text = string.Empty;
        _selectedMaterialId = result;
        PopulateMaterialSelector();
        BindSelectedMaterial();
        SetStatus($"Created res://data/materials/{result}.json");
    }

    private void SaveSelectedMaterial()
    {
        if (_store == null || !TryGetSelectedMaterial(out var mat)) return;
        try
        {
            var msg = _store.SaveMaterial(mat);
            PopulateMaterialSelector();
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            SetStatus($"Material save failed: {ex.Message}", isError: true);
        }
    }

    private void SaveAllMaterials()
    {
        if (_store == null) return;
        try
        {
            var msg = _store.SaveAllMaterials();
            PopulateMaterialSelector();
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            SetStatus($"Materials save failed: {ex.Message}", isError: true);
        }
    }

    private void ResetSelectedMaterial()
    {
        if (_store == null) return;
        if (_store.ResetMaterialToDefault(_selectedMaterialId))
        {
            BindSelectedMaterial();
            PopulateMaterialSelector();
            SetStatus($"Reset '{_selectedMaterialId}' to built-in defaults (unsaved).");
        }
    }

    private void DeleteSelectedCustomMaterial()
    {
        if (_store == null) return;
        var (ok, msg) = _store.DeleteCustomMaterial(_selectedMaterialId);
        if (ok)
        {
            _selectedMaterialId = "concrete";
            PopulateMaterialSelector();
            BindSelectedMaterial();
        }
        SetStatus(msg, isError: !ok);
    }

    private void FilterToolSections(int selectionIndex)
    {
        for (int i = 0; i < _toolSections.Count; i++)
        {
            _toolSections[i].Visible = selectionIndex == 0 || (i + 1) == selectionIndex;
        }
    }

    private void SaveToolsPreset()
    {
        if (_store == null) return;
        try
        {
            SetStatus(_store.SaveTools());
        }
        catch (Exception ex)
        {
            SetStatus($"Failed saving default_tools.json: {ex.Message}", isError: true);
        }
    }

    private void ApplyWindPreset(float speed, float gustAmp, float gustFreq)
    {
        if (_store == null) return;
        var a = _store.Catalog.Atmosphere;
        a.WindSpeed = speed;
        a.WindGustAmplitude = gustAmp;
        a.WindGustFreq = gustFreq;
        BindAtmosphere();
    }

    private void SaveAtmospherePreset()
    {
        if (_store == null) return;
        try
        {
            SetStatus(_store.SaveAtmosphere());
        }
        catch (Exception ex)
        {
            SetStatus($"Failed saving default_atmosphere.json: {ex.Message}", isError: true);
        }
    }

    private void SaveAllPresets()
    {
        if (_store == null) return;
        try
        {
            SetStatus(_store.SaveAll());
        }
        catch (Exception ex)
        {
            SetStatus($"Save All failed: {ex.Message}", isError: true);
        }
    }

    // -------------------------------------------------------------------------
    // BLENDER PROCESS CALLBACKS (always delivered on Godot main thread)
    // -------------------------------------------------------------------------
    private void OnBlenderLogLine(string line, bool isError)
    {
        if (!IsInstanceValid(this) || IsQueuedForDeletion()) return;
        AppendLogLine(line, isError);
    }

    private void OnBlenderRunningChanged(bool running)
    {
        if (!IsInstanceValid(this) || IsQueuedForDeletion()) return;
        if (_rebuildPieceBtn != null) _rebuildPieceBtn.Disabled = running;
        if (_rebuildAllBtn != null) _rebuildAllBtn.Disabled = running;
        if (_cancelBlenderBtn != null) _cancelBlenderBtn.Disabled = !running;
        if (_blenderStateLabel != null)
        {
            _blenderStateLabel.Text = running ? "Blender Log (Running...)" : "Blender Log (Idle)";
            _blenderStateLabel.AddThemeColorOverride("font_color",
                running ? new Color(0.98f, 0.80f, 0.35f) : new Color(0.70f, 0.78f, 0.86f));
        }
    }

    private void OnBlenderBuildCompleted(bool succeeded, int exitCode, double elapsedSec, bool wasCanceled)
    {
        if (!IsInstanceValid(this) || IsQueuedForDeletion()) return;
        if (TryGetSelectedPiece(out var piece))
        {
            UpdatePieceAssetStatus(piece);
        }

        if (wasCanceled)
        {
            SetStatus($"Blender build canceled ({elapsedSec:F1}s).", isError: true);
        }
        else if (succeeded)
        {
            SetStatus($"Blender rebuild succeeded in {elapsedSec:F1}s (FileSystem scanned).");
        }
        else
        {
            SetStatus($"Blender exited with code {exitCode}. Check log.", isError: true);
        }
    }

    private void AppendLogLine(string line, bool isError)
    {
        if (_blenderLog == null) return;
        var escaped = line.Replace("[", "[lb]");
        var colorHex = isError ? "#F28B82" : "#D6E2EE";
        if (!isError && line.StartsWith("[OK]", StringComparison.Ordinal))
        {
            colorHex = "#81C995";
        }
        else if (!isError && line.StartsWith("[SandboxForge]", StringComparison.Ordinal))
        {
            colorHex = "#8AB4F8";
        }

        _blenderLog.AppendText($"[color={colorHex}]{escaped}[/color]\n");
    }

    private void SetStatus(string message, bool isError = false)
    {
        if (_statusLabel == null) return;
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        _statusLabel.Text = $"[{stamp}] {message}";
        _statusLabel.TooltipText = _statusLabel.Text;
        _statusLabel.AddThemeColorOverride("font_color",
            isError ? new Color(0.96f, 0.56f, 0.52f) : new Color(0.68f, 0.84f, 0.76f));
    }

    private bool TryGetSelectedPiece(out PieceSpec piece)
    {
        if (_store != null && _store.Catalog.Pieces.TryGetValue(_selectedPieceId, out var found))
        {
            piece = found;
            return true;
        }
        piece = null!;
        return false;
    }

    private bool TryGetSelectedMaterial(out MaterialSpec material)
    {
        if (_store != null && _store.Catalog.Materials.TryGetValue(_selectedMaterialId, out var found))
        {
            material = found;
            return true;
        }
        material = null!;
        return false;
    }

    private static void EnsureFracturePathsCount(PieceSpec piece, int count)
    {
        if (piece.FractureVariantPaths.Length >= count) return;
        var expanded = new string[count];
        for (int i = 0; i < count; i++)
        {
            expanded[i] = i < piece.FractureVariantPaths.Length
                ? piece.FractureVariantPaths[i]
                : $"res://assets/meshes/fractured/{piece.Id}_frac_{(char)('a' + i)}.glb";
        }
        piece.FractureVariantPaths = expanded;
    }
}
#endif
