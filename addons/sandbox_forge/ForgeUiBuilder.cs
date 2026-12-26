#if TOOLS
using System;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Procedural Godot 4 Editor Control helpers for compact, inspector-aligned
/// rows inside the right-hand Sandbox Forge dock.
/// </summary>
internal static class ForgeUiBuilder
{
    public static VBoxContainer CreateScrollTab(TabContainer tabs, string title)
    {
        var scroll = new ScrollContainer
        {
            Name = title,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto
        };
        tabs.AddChild(scroll);

        var margin = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        margin.AddThemeConstantOverride("margin_left", 6);
        margin.AddThemeConstantOverride("margin_right", 6);
        margin.AddThemeConstantOverride("margin_top", 6);
        margin.AddThemeConstantOverride("margin_bottom", 8);
        scroll.AddChild(margin);

        var body = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        body.AddThemeConstantOverride("separation", 8);
        margin.AddChild(body);

        return body;
    }

    public static VBoxContainer CreateSection(Container parent, string title, out PanelContainer sectionPanel)
    {
        sectionPanel = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        var panelStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.14f, 0.15f, 0.18f, 0.55f),
            BorderColor = new Color(0.32f, 0.36f, 0.42f, 0.55f),
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 6,
            ContentMarginBottom = 8
        };
        sectionPanel.AddThemeStyleboxOverride("panel", panelStyle);
        parent.AddChild(sectionPanel);

        var vbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        vbox.AddThemeConstantOverride("separation", 5);
        sectionPanel.AddChild(vbox);

        var header = new Label
        {
            Text = title,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        header.AddThemeFontSizeOverride("font_size", 12);
        header.AddThemeColorOverride("font_color", new Color(0.82f, 0.89f, 0.96f, 1.0f));
        vbox.AddChild(header);

        var sep = new HSeparator();
        vbox.AddChild(sep);

        return vbox;
    }

    public static VBoxContainer CreateSection(Container parent, string title) =>
        CreateSection(parent, title, out _);

    public static SpinBox AddFloatRow(
        Container parent,
        string label,
        double min,
        double max,
        double step,
        string suffix,
        Action<float> onChanged,
        string? tooltip = null)
    {
        var row = CreateLabeledRow(parent, label, tooltip);
        var spin = new SpinBox
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            AllowGreater = true,
            AllowLesser = min < 0,
            Suffix = suffix,
            CustomMinimumSize = new Vector2(118, 0),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            TooltipText = tooltip ?? string.Empty
        };
        spin.ValueChanged += value => onChanged((float)value);
        row.AddChild(spin);
        return spin;
    }

    public static SpinBox AddIntRow(
        Container parent,
        string label,
        int min,
        int max,
        string suffix,
        Action<int> onChanged,
        string? tooltip = null)
    {
        var row = CreateLabeledRow(parent, label, tooltip);
        var spin = new SpinBox
        {
            MinValue = min,
            MaxValue = max,
            Step = 1,
            Rounded = true,
            Suffix = suffix,
            CustomMinimumSize = new Vector2(118, 0),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            TooltipText = tooltip ?? string.Empty
        };
        spin.ValueChanged += value => onChanged((int)Math.Round(value));
        row.AddChild(spin);
        return spin;
    }

    public static (SpinBox X, SpinBox Y, SpinBox Z) AddVec3Row(
        Container parent,
        string label,
        double min,
        double max,
        double step,
        string suffix,
        Action<int, float> onAxisChanged,
        string? tooltip = null)
    {
        var block = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        block.AddThemeConstantOverride("separation", 2);
        parent.AddChild(block);

        var lbl = new Label
        {
            Text = label,
            TooltipText = tooltip ?? string.Empty
        };
        lbl.AddThemeFontSizeOverride("font_size", 12);
        block.AddChild(lbl);

        var axesRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        axesRow.AddThemeConstantOverride("separation", 4);
        block.AddChild(axesRow);

        SpinBox MakeAxis(int idx, string prefix)
        {
            var spin = new SpinBox
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                Prefix = prefix,
                Suffix = suffix,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(68, 0),
                TooltipText = tooltip ?? string.Empty
            };
            spin.ValueChanged += value => onAxisChanged(idx, (float)value);
            axesRow.AddChild(spin);
            return spin;
        }

        return (MakeAxis(0, "X "), MakeAxis(1, "Y "), MakeAxis(2, "Z "));
    }

    public static (SpinBox X, SpinBox Y, SpinBox Z) AddIntVec3Row(
        Container parent,
        string label,
        int min,
        int max,
        Action<int, int> onAxisChanged,
        string? tooltip = null)
    {
        var block = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        block.AddThemeConstantOverride("separation", 2);
        parent.AddChild(block);

        var lbl = new Label
        {
            Text = label,
            TooltipText = tooltip ?? string.Empty
        };
        lbl.AddThemeFontSizeOverride("font_size", 12);
        block.AddChild(lbl);

        var axesRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        axesRow.AddThemeConstantOverride("separation", 4);
        block.AddChild(axesRow);

        SpinBox MakeAxis(int idx, string prefix)
        {
            var spin = new SpinBox
            {
                MinValue = min,
                MaxValue = max,
                Step = 1,
                Rounded = true,
                Prefix = prefix,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(68, 0),
                TooltipText = tooltip ?? string.Empty
            };
            spin.ValueChanged += value => onAxisChanged(idx, (int)Math.Round(value));
            axesRow.AddChild(spin);
            return spin;
        }

        return (MakeAxis(0, "X "), MakeAxis(1, "Y "), MakeAxis(2, "Z "));
    }

    public static LineEdit AddTextRow(
        Container parent,
        string label,
        Action<string> onChanged,
        string? placeholder = null,
        bool readOnly = false,
        string? tooltip = null)
    {
        var row = CreateLabeledRow(parent, label, tooltip);
        var edit = new LineEdit
        {
            PlaceholderText = placeholder ?? string.Empty,
            Editable = !readOnly,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(120, 0),
            TooltipText = tooltip ?? string.Empty
        };
        edit.TextChanged += text => onChanged(text);
        row.AddChild(edit);
        return edit;
    }

    public static CheckBox AddCheckRow(
        Container parent,
        string label,
        Action<bool> onChanged,
        string? tooltip = null)
    {
        var check = new CheckBox
        {
            Text = label,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = tooltip ?? string.Empty
        };
        check.Toggled += pressed => onChanged(pressed);
        parent.AddChild(check);
        return check;
    }

    public static OptionButton AddDropdownRow(
        Container parent,
        string label,
        Action<int> onSelected,
        string? tooltip = null)
    {
        var row = CreateLabeledRow(parent, label, tooltip);
        var option = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(130, 0),
            TooltipText = tooltip ?? string.Empty
        };
        option.ItemSelected += idx => onSelected((int)idx);
        row.AddChild(option);
        return option;
    }

    public static (ColorPickerButton Picker, LineEdit HexEdit) AddColorHexRow(
        Container parent,
        string label,
        Action<string> onHexChanged,
        string? tooltip = null)
    {
        var row = CreateLabeledRow(parent, label, tooltip);

        var picker = new ColorPickerButton
        {
            EditAlpha = false,
            CustomMinimumSize = new Vector2(44, 26),
            TooltipText = tooltip ?? string.Empty
        };

        var hexEdit = new LineEdit
        {
            PlaceholderText = "#RRGGBB",
            CustomMinimumSize = new Vector2(92, 0),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            TooltipText = "HTML hex color (#RRGGBB)"
        };

        bool syncing = false;
        picker.ColorChanged += color =>
        {
            if (syncing) return;
            syncing = true;
            var hex = "#" + color.ToHtml(false).ToUpperInvariant();
            hexEdit.Text = hex;
            syncing = false;
            onHexChanged(hex);
        };

        hexEdit.TextSubmitted += raw => ApplyHex(raw);
        hexEdit.FocusExited += () => ApplyHex(hexEdit.Text);

        void ApplyHex(string raw)
        {
            if (syncing) return;
            var candidate = raw.Trim();
            if (!candidate.StartsWith('#'))
            {
                candidate = "#" + candidate;
            }
            if (Color.HtmlIsValid(candidate))
            {
                syncing = true;
                var parsed = Color.FromHtml(candidate);
                picker.Color = parsed;
                var normalized = "#" + parsed.ToHtml(false).ToUpperInvariant();
                hexEdit.Text = normalized;
                syncing = false;
                onHexChanged(normalized);
            }
        }

        row.AddChild(picker);
        row.AddChild(hexEdit);
        return (picker, hexEdit);
    }

    public static Button CreateButton(string text, Action onPressed, string? tooltip = null, bool expand = false)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip ?? string.Empty,
            SizeFlagsHorizontal = expand ? Control.SizeFlags.ExpandFill : Control.SizeFlags.ShrinkBegin
        };
        btn.Pressed += onPressed;
        return btn;
    }

    private static HBoxContainer CreateLabeledRow(Container parent, string label, string? tooltip)
    {
        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        row.AddThemeConstantOverride("separation", 6);
        parent.AddChild(row);

        var lbl = new Label
        {
            Text = label,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            TooltipText = tooltip ?? label
        };
        lbl.AddThemeFontSizeOverride("font_size", 12);
        row.AddChild(lbl);
        return row;
    }
}
#endif
