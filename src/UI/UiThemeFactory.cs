using System;
using System.Collections.Generic;
using Godot;

namespace DestructionSandbox.UI;

/// <summary>
/// Procedural Houdini / ABRISS architectural studio UI theme and component factory.
/// Uses warm-charcoal translucent glass panels, frosted off-white active states,
/// hairline borders, and restrained drafting typography with zero external .tres/.tscn dependencies.
/// </summary>
public static class UiThemeFactory
{
    // --- Architectural Studio Palette ---
    public static readonly Color GlassDark = new(0.106f, 0.118f, 0.137f, 0.86f);
    public static readonly Color GlassDarkElevated = new(0.135f, 0.149f, 0.173f, 0.92f);
    public static readonly Color GlassDrawer = new(0.098f, 0.110f, 0.129f, 0.92f);
    public static readonly Color GlassSection = new(0.155f, 0.170f, 0.196f, 0.62f);

    public static readonly Color GlassLight = new(0.953f, 0.961f, 0.973f, 0.95f);
    public static readonly Color GlassLightHover = new(1.0f, 1.0f, 1.0f, 0.98f);
    public static readonly Color SurfaceButton = new(0.184f, 0.200f, 0.227f, 0.72f);
    public static readonly Color SurfaceButtonHover = new(0.251f, 0.275f, 0.314f, 0.88f);
    public static readonly Color SurfaceButtonPressed = new(0.140f, 0.153f, 0.176f, 0.92f);

    public static readonly Color BorderHairline = new(0.95f, 0.97f, 1.0f, 0.14f);
    public static readonly Color BorderHairlineStrong = new(0.95f, 0.97f, 1.0f, 0.28f);
    public static readonly Color BorderDarkHairline = new(0.11f, 0.13f, 0.16f, 0.22f);
    public static readonly Color ShadowStudio = new(0.03f, 0.04f, 0.06f, 0.26f);

    public static readonly Color InkLight = new(0.933f, 0.945f, 0.961f, 1.0f);
    public static readonly Color InkMuted = new(0.620f, 0.655f, 0.706f, 1.0f);
    public static readonly Color InkDark = new(0.102f, 0.114f, 0.133f, 1.0f);
    public static readonly Color InkDarkMuted = new(0.320f, 0.353f, 0.400f, 1.0f);

    // Restrained industrial drafting accents (no neon purple)
    public static readonly Color AccentDraftBlue = new(0.333f, 0.608f, 0.824f, 1.0f);
    public static readonly Color AccentDraftBlueSoft = new(0.333f, 0.608f, 0.824f, 0.22f);
    public static readonly Color AccentAmber = new(0.855f, 0.565f, 0.204f, 1.0f);
    public static readonly Color AccentAmberBg = new(0.855f, 0.565f, 0.204f, 0.92f);
    public static readonly Color AccentVermilion = new(0.792f, 0.282f, 0.220f, 1.0f);
    public static readonly Color AccentVermilionHover = new(0.875f, 0.345f, 0.275f, 1.0f);
    public static readonly Color AccentSafeGreen = new(0.282f, 0.678f, 0.478f, 1.0f);

    private static Theme? _cachedTheme;
    private static ImageTexture? _grabberTex;
    private static ImageTexture? _grabberHoverTex;

    public static Theme GetOrCreateStudioTheme()
    {
        if (_cachedTheme != null) return _cachedTheme;

        var theme = new Theme
        {
            DefaultFontSize = 12
        };

        // Base Label
        theme.SetColor("font_color", "Label", InkLight);
        theme.SetFontSize("font_size", "Label", 12);

        // PanelContainer
        theme.SetStylebox("panel", "PanelContainer", CreateGlassPanelStyle(GlassDark, 10, 8, 8));

        // Button
        var btnNormal = CreateButtonStyle(SurfaceButton, BorderHairline, 6, 9, 5);
        var btnHover = CreateButtonStyle(SurfaceButtonHover, BorderHairlineStrong, 6, 9, 5);
        var btnPressed = CreateButtonStyle(GlassLight, GlassLight, 6, 9, 5);
        var btnDisabled = CreateButtonStyle(new Color(0.14f, 0.15f, 0.17f, 0.40f), new Color(1f, 1f, 1f, 0.06f), 6, 9, 5);
        var btnFocus = CreateFocusOutlineStyle(6);

        theme.SetStylebox("normal", "Button", btnNormal);
        theme.SetStylebox("hover", "Button", btnHover);
        theme.SetStylebox("pressed", "Button", btnPressed);
        theme.SetStylebox("hover_pressed", "Button", CreateButtonStyle(GlassLightHover, GlassLightHover, 6, 9, 5));
        theme.SetStylebox("disabled", "Button", btnDisabled);
        theme.SetStylebox("focus", "Button", btnFocus);

        theme.SetColor("font_color", "Button", InkLight);
        theme.SetColor("font_hover_color", "Button", Colors.White);
        theme.SetColor("font_pressed_color", "Button", InkDark);
        theme.SetColor("font_hover_pressed_color", "Button", InkDark);
        theme.SetColor("font_focus_color", "Button", InkLight);
        theme.SetColor("font_disabled_color", "Button", new Color(0.50f, 0.53f, 0.58f, 0.65f));
        theme.SetFontSize("font_size", "Button", 12);

        // OptionButton
        theme.SetStylebox("normal", "OptionButton", CreateButtonStyle(SurfaceButton, BorderHairline, 6, 10, 5));
        theme.SetStylebox("hover", "OptionButton", CreateButtonStyle(SurfaceButtonHover, BorderHairlineStrong, 6, 10, 5));
        theme.SetStylebox("pressed", "OptionButton", CreateButtonStyle(SurfaceButtonPressed, AccentDraftBlue, 6, 10, 5));
        theme.SetStylebox("focus", "OptionButton", btnFocus);
        theme.SetColor("font_color", "OptionButton", InkLight);
        theme.SetColor("font_hover_color", "OptionButton", Colors.White);
        theme.SetColor("font_pressed_color", "OptionButton", InkLight);
        theme.SetFontSize("font_size", "OptionButton", 12);

        // PopupMenu (used by OptionButton)
        var popupPanel = CreateGlassPanelStyle(GlassDarkElevated, 8, 6, 6);
        popupPanel.BorderColor = BorderHairlineStrong;
        theme.SetStylebox("panel", "PopupMenu", popupPanel);
        theme.SetStylebox("hover", "PopupMenu", CreateButtonStyle(AccentDraftBlueSoft, AccentDraftBlue, 5, 8, 4));
        theme.SetColor("font_color", "PopupMenu", InkLight);
        theme.SetColor("font_hover_color", "PopupMenu", Colors.White);
        theme.SetFontSize("font_size", "PopupMenu", 12);

        // LineEdit
        var inputNormal = CreateButtonStyle(new Color(0.08f, 0.09f, 0.11f, 0.85f), BorderHairline, 5, 8, 5);
        var inputFocus = CreateButtonStyle(new Color(0.09f, 0.105f, 0.13f, 0.95f), AccentDraftBlue, 5, 8, 5);
        theme.SetStylebox("normal", "LineEdit", inputNormal);
        theme.SetStylebox("focus", "LineEdit", inputFocus);
        theme.SetColor("font_color", "LineEdit", InkLight);
        theme.SetColor("font_placeholder_color", "LineEdit", InkMuted);
        theme.SetColor("caret_color", "LineEdit", AccentDraftBlue);
        theme.SetColor("selection_color", "LineEdit", AccentDraftBlueSoft);
        theme.SetFontSize("font_size", "LineEdit", 12);

        // CheckButton
        theme.SetColor("font_color", "CheckButton", InkLight);
        theme.SetColor("font_hover_color", "CheckButton", Colors.White);
        theme.SetColor("font_pressed_color", "CheckButton", InkLight);
        theme.SetColor("font_hover_pressed_color", "CheckButton", Colors.White);
        theme.SetFontSize("font_size", "CheckButton", 12);

        // HSlider
        var sliderTrack = new StyleBoxFlat
        {
            BgColor = new Color(1f, 1f, 1f, 0.14f),
            ContentMarginTop = 2,
            ContentMarginBottom = 2
        };
        sliderTrack.SetCornerRadiusAll(2);

        var sliderFill = new StyleBoxFlat
        {
            BgColor = AccentDraftBlue,
            ContentMarginTop = 2,
            ContentMarginBottom = 2
        };
        sliderFill.SetCornerRadiusAll(2);

        var sliderFillHover = new StyleBoxFlat
        {
            BgColor = new Color(0.45f, 0.72f, 0.93f, 1.0f),
            ContentMarginTop = 2,
            ContentMarginBottom = 2
        };
        sliderFillHover.SetCornerRadiusAll(2);

        _grabberTex ??= BuildCircleTexture(14, GlassLight, new Color(0.12f, 0.14f, 0.18f, 0.65f));
        _grabberHoverTex ??= BuildCircleTexture(16, Colors.White, AccentDraftBlue);

        theme.SetStylebox("slider", "HSlider", sliderTrack);
        theme.SetStylebox("grabber_area", "HSlider", sliderFill);
        theme.SetStylebox("grabber_area_highlight", "HSlider", sliderFillHover);
        theme.SetIcon("grabber", "HSlider", _grabberTex);
        theme.SetIcon("grabber_highlight", "HSlider", _grabberHoverTex);
        theme.SetIcon("grabber_disabled", "HSlider", _grabberTex);

        // ProgressBar
        var pbBg = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.10f) };
        pbBg.SetCornerRadiusAll(3);
        var pbFill = new StyleBoxFlat { BgColor = AccentAmber };
        pbFill.SetCornerRadiusAll(3);
        theme.SetStylebox("background", "ProgressBar", pbBg);
        theme.SetStylebox("fill", "ProgressBar", pbFill);

        // VScrollBar
        var scrollBg = new StyleBoxFlat
        {
            BgColor = new Color(1f, 1f, 1f, 0.04f),
            ContentMarginLeft = 3,
            ContentMarginRight = 3
        };
        scrollBg.SetCornerRadiusAll(3);
        var scrollGrab = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.22f) };
        scrollGrab.SetCornerRadiusAll(3);
        var scrollGrabHover = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.40f) };
        scrollGrabHover.SetCornerRadiusAll(3);
        theme.SetStylebox("scroll", "VScrollBar", scrollBg);
        theme.SetStylebox("grabber", "VScrollBar", scrollGrab);
        theme.SetStylebox("grabber_highlight", "VScrollBar", scrollGrabHover);
        theme.SetStylebox("grabber_pressed", "VScrollBar", scrollGrabHover);

        // TooltipPanel
        var tipStyle = CreateGlassPanelStyle(GlassLight, 6, 8, 5);
        tipStyle.BorderColor = BorderDarkHairline;
        tipStyle.ShadowSize = 8;
        theme.SetStylebox("panel", "TooltipPanel", tipStyle);
        theme.SetColor("font_color", "TooltipLabel", InkDark);
        theme.SetFontSize("font_size", "TooltipLabel", 11);

        // HSeparator / VSeparator
        var hSep = new StyleBoxLine { Color = BorderHairline, Thickness = 1 };
        var vSep = new StyleBoxLine { Color = BorderHairline, Thickness = 1, Vertical = true };
        theme.SetStylebox("separator", "HSeparator", hSep);
        theme.SetStylebox("separator", "VSeparator", vSep);

        _cachedTheme = theme;
        return theme;
    }

    public static StyleBoxFlat CreateGlassPanelStyle(
        Color bg,
        int radius = 10,
        int padX = 10,
        int padY = 8,
        bool withShadow = true)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = BorderHairline,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
            AntiAliasing = true,
            AntiAliasingSize = 1.0f
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(radius);
        if (withShadow)
        {
            sb.ShadowColor = ShadowStudio;
            sb.ShadowSize = 12;
            sb.ShadowOffset = new Vector2(0f, 3f);
        }
        return sb;
    }

    public static StyleBoxFlat CreateButtonStyle(
        Color bg,
        Color border,
        int radius = 6,
        int padX = 10,
        int padY = 5)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
            AntiAliasing = true,
            AntiAliasingSize = 1.0f
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(radius);
        return sb;
    }

    public static StyleBoxFlat CreateFocusOutlineStyle(int radius = 6)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = new Color(AccentDraftBlue.R, AccentDraftBlue.G, AccentDraftBlue.B, 0.55f),
            AntiAliasing = true
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(radius);
        return sb;
    }

    public static void ApplyAccentButtonStyle(
        Button btn,
        Color normalBg,
        Color hoverBg,
        Color textColor,
        int radius = 6,
        int padX = 10,
        int padY = 5)
    {
        btn.AddThemeStyleboxOverride("normal", CreateButtonStyle(normalBg, new Color(1f, 1f, 1f, 0.18f), radius, padX, padY));
        btn.AddThemeStyleboxOverride("hover", CreateButtonStyle(hoverBg, new Color(1f, 1f, 1f, 0.34f), radius, padX, padY));
        btn.AddThemeStyleboxOverride("pressed", CreateButtonStyle(normalBg.Darkened(0.12f), new Color(1f, 1f, 1f, 0.30f), radius, padX, padY));
        btn.AddThemeStyleboxOverride("hover_pressed", CreateButtonStyle(hoverBg, new Color(1f, 1f, 1f, 0.34f), radius, padX, padY));
        btn.AddThemeColorOverride("font_color", textColor);
        btn.AddThemeColorOverride("font_hover_color", textColor);
        btn.AddThemeColorOverride("font_pressed_color", textColor);
        btn.AddThemeColorOverride("font_hover_pressed_color", textColor);
    }

    public static Button CreatePillButton(
        string text,
        bool toggleMode = false,
        string? tooltip = null,
        int fontSize = 12,
        int padX = 10,
        int padY = 5)
    {
        var btn = new Button
        {
            Text = text,
            ToggleMode = toggleMode,
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand
        };
        if (!string.IsNullOrEmpty(tooltip))
            btn.TooltipText = tooltip;

        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeStyleboxOverride("normal", CreateButtonStyle(SurfaceButton, BorderHairline, 6, padX, padY));
        btn.AddThemeStyleboxOverride("hover", CreateButtonStyle(SurfaceButtonHover, BorderHairlineStrong, 6, padX, padY));
        btn.AddThemeStyleboxOverride("pressed", CreateButtonStyle(GlassLight, GlassLight, 6, padX, padY));
        btn.AddThemeStyleboxOverride("hover_pressed", CreateButtonStyle(GlassLightHover, GlassLightHover, 6, padX, padY));
        return btn;
    }

    public static Label CreateSectionHeader(string title, string? rightHint = null, HBoxContainer? outRow = null)
    {
        var lbl = new Label
        {
            Text = title.ToUpperInvariant(),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        lbl.AddThemeFontSizeOverride("font_size", 10);
        lbl.AddThemeColorOverride("font_color", InkMuted);

        if (outRow != null)
        {
            lbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            outRow.AddChild(lbl);
            if (!string.IsNullOrEmpty(rightHint))
            {
                var hint = new Label
                {
                    Text = rightHint,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                hint.AddThemeFontSizeOverride("font_size", 10);
                hint.AddThemeColorOverride("font_color", new Color(InkMuted.R, InkMuted.G, InkMuted.B, 0.72f));
                outRow.AddChild(hint);
            }
        }
        return lbl;
    }

    public static PanelContainer CreateSectionCard(out VBoxContainer body, string? title = null)
    {
        var card = new PanelContainer();
        var style = CreateGlassPanelStyle(GlassSection, 8, 10, 8, withShadow: false);
        style.BorderColor = new Color(1f, 1f, 1f, 0.09f);
        card.AddThemeStyleboxOverride("panel", style);

        body = new VBoxContainer();
        body.AddThemeConstantOverride("separation", 6);
        card.AddChild(body);

        if (!string.IsNullOrEmpty(title))
        {
            var hdr = CreateSectionHeader(title);
            body.AddChild(hdr);
            var div = new HSeparator();
            div.AddThemeConstantOverride("separation", 2);
            body.AddChild(div);
        }

        return card;
    }

    public static Control CreateHairlineVDivider(float height = 22f)
    {
        var sep = new ColorRect
        {
            Color = BorderHairline,
            CustomMinimumSize = new Vector2(1f, height),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        return sep;
    }

    public sealed class SliderBinding
    {
        public VBoxContainer Root { get; init; } = null!;
        public HSlider Slider { get; init; } = null!;
        public Label ValueLabel { get; init; } = null!;
        public Action Refresh { get; init; } = null!;
    }

    public static SliderBinding CreateLiveSlider(
        string label,
        double min,
        double max,
        double step,
        Func<double> getter,
        Action<double> setter,
        string format = "0.##",
        string suffix = "",
        Action? onChanged = null)
    {
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 2);

        var topRow = new HBoxContainer();
        var nameLbl = new Label
        {
            Text = label,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        nameLbl.AddThemeFontSizeOverride("font_size", 11);
        nameLbl.AddThemeColorOverride("font_color", InkLight);

        var valLbl = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            CustomMinimumSize = new Vector2(56f, 0f)
        };
        valLbl.AddThemeFontSizeOverride("font_size", 11);
        valLbl.AddThemeColorOverride("font_color", AccentDraftBlue);

        topRow.AddChild(nameLbl);
        topRow.AddChild(valLbl);
        root.AddChild(topRow);

        var slider = new HSlider
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 18f),
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand
        };
        root.AddChild(slider);

        bool syncing = false;

        void Refresh()
        {
            syncing = true;
            double v = Math.Clamp(getter(), min, max);
            slider.Value = v;
            valLbl.Text = string.IsNullOrEmpty(suffix) ? v.ToString(format) : $"{v.ToString(format)}{suffix}";
            syncing = false;
        }

        slider.ValueChanged += v =>
        {
            if (syncing) return;
            setter(v);
            valLbl.Text = string.IsNullOrEmpty(suffix) ? v.ToString(format) : $"{v.ToString(format)}{suffix}";
            onChanged?.Invoke();
        };

        Refresh();

        return new SliderBinding
        {
            Root = root,
            Slider = slider,
            ValueLabel = valLbl,
            Refresh = Refresh
        };
    }

    public static Color ParseHexOrDefault(string hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            return Color.FromHtml(hex.Trim());
        }
        catch
        {
            return fallback;
        }
    }

    public static string ToHexRgb(Color c)
    {
        int r = Mathf.Clamp(Mathf.RoundToInt(c.R * 255f), 0, 255);
        int g = Mathf.Clamp(Mathf.RoundToInt(c.G * 255f), 0, 255);
        int b = Mathf.Clamp(Mathf.RoundToInt(c.B * 255f), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public static ImageTexture BuildCircleTexture(int diameter, Color fill, Color ring)
    {
        var img = Image.CreateEmpty(diameter, diameter, false, Image.Format.Rgba8);
        float center = (diameter - 1) * 0.5f;
        float radius = diameter * 0.5f - 1.0f;
        float innerRadius = radius - 1.35f;

        for (int y = 0; y < diameter; y++)
        {
            for (int x = 0; x < diameter; x++)
            {
                float dx = x - center;
                float dy = y - center;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                if (dist > radius + 0.7f)
                {
                    img.SetPixel(x, y, Colors.Transparent);
                }
                else if (dist > innerRadius)
                {
                    float aa = Mathf.Clamp((radius + 0.7f - dist) / 1.1f, 0f, 1f);
                    img.SetPixel(x, y, new Color(ring.R, ring.G, ring.B, ring.A * aa));
                }
                else
                {
                    img.SetPixel(x, y, fill);
                }
            }
        }

        return ImageTexture.CreateFromImage(img);
    }

    public static ImageTexture BuildSwatchTexture(Color color, int size = 14)
    {
        var img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        var border = new Color(1f, 1f, 1f, 0.35f);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool edge = x == 0 || y == 0 || x == size - 1 || y == size - 1;
                bool corner = (x == 0 || x == size - 1) && (y == 0 || y == size - 1);
                if (corner)
                    img.SetPixel(x, y, Colors.Transparent);
                else if (edge)
                    img.SetPixel(x, y, border);
                else
                    img.SetPixel(x, y, color);
            }
        }
        return ImageTexture.CreateFromImage(img);
    }
}
