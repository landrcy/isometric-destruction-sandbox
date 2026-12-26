using System;
using Godot;

namespace DestructionSandbox.UI;

/// <summary>
/// Custom _Draw() interactive architectural Wind Compass Dial (0..360 deg).
/// Uses the exact engine XZ convention (0 deg = +X East, 90 deg = +Z South,
/// 180 deg = -X West, 270 deg = -Z North) matching ThermalHeatCore and FluidSpatialCore.
/// Top-level partial Control so Godot 4 .NET registers its ScriptPath and native callbacks.
/// </summary>
public partial class WindCompassDial : Control
{
    private float _directionDeg = 32f;
    private float _speed = 5.5f;
    private float _gust = 2.0f;
    private float _animTime;
    private bool _dragging;

    public event Action<float>? DirectionSteered;

    public WindCompassDial()
    {
        MouseFilter = MouseFilterEnum.Stop;
        MouseDefaultCursorShape = CursorShape.PointingHand;
    }

    public void SetWindState(float dirDeg, float speed, float gust)
    {
        _directionDeg = ((dirDeg % 360f) + 360f) % 360f;
        _speed = MathF.Max(0f, speed);
        _gust = MathF.Max(0f, gust);
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree()) return;
        float dt = (float)delta;
        float unscaledDt = Engine.TimeScale > 0.01 ? dt / (float)Engine.TimeScale : dt;
        _animTime += Mathf.Clamp(unscaledDt, 0.001f, 0.05f);
        if (_speed > 0.25f)
            QueueRedraw();
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            _dragging = mb.Pressed;
            if (_dragging)
                SteerToLocalPos(mb.Position);
            AcceptEvent();
        }
        else if (@event is InputEventMouseMotion mm && _dragging)
        {
            SteerToLocalPos(mm.Position);
            AcceptEvent();
        }
    }

    private void SteerToLocalPos(Vector2 localPos)
    {
        Vector2 delta = localPos - Size * 0.5f;
        if (delta.LengthSquared() < 4f) return;

        // Match ThermalHeatCore: (cos(deg), sin(deg)) -> (+X East, +Z South)
        float deg = Mathf.RadToDeg(Mathf.Atan2(delta.Y, delta.X));
        deg = ((deg % 360f) + 360f) % 360f;
        _directionDeg = Mathf.Round(deg);
        DirectionSteered?.Invoke(_directionDeg);
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 c = Size * 0.5f;
        float outerR = MathF.Min(Size.X, Size.Y) * 0.5f - 4f;
        float innerR = outerR * 0.56f;

        // Frosted dial disc + hairline architectural rings
        DrawCircle(c, outerR, new Color(0.08f, 0.09f, 0.11f, 0.72f));
        DrawArc(c, outerR, 0f, Mathf.Tau, 48, UiThemeFactory.BorderHairlineStrong, 1.25f, antialiased: true);
        DrawArc(c, innerR, 0f, Mathf.Tau, 36, new Color(1f, 1f, 1f, 0.08f), 1.0f, antialiased: true);

        // 12 drafting ticks (every 30 deg)
        for (int i = 0; i < 12; i++)
        {
            float a = Mathf.DegToRad(i * 30f);
            Vector2 dir = new(Mathf.Cos(a), Mathf.Sin(a));
            bool cardinal = i % 3 == 0;
            float r0 = outerR - (cardinal ? 6.5f : 3.5f);
            Color tickCol = cardinal ? UiThemeFactory.BorderHairlineStrong : UiThemeFactory.BorderHairline;
            DrawLine(c + dir * r0, c + dir * (outerR - 1f), tickCol, cardinal ? 1.3f : 1.0f, antialiased: true);
        }

        // Cardinal letters (-Z North top, +X East right, +Z South bottom, -X West left)
        Font? font = GetThemeDefaultFont();
        if (font != null)
        {
            const int fSize = 9;
            Color lblCol = new(0.75f, 0.78f, 0.83f, 0.78f);
            DrawCenteredGlyph(font, fSize, "N", c + new Vector2(0f, -(outerR - 12f)), lblCol);
            DrawCenteredGlyph(font, fSize, "E", c + new Vector2(outerR - 12f, 0f), lblCol);
            DrawCenteredGlyph(font, fSize, "S", c + new Vector2(0f, outerR - 12f), lblCol);
            DrawCenteredGlyph(font, fSize, "W", c + new Vector2(-(outerR - 12f), 0f), lblCol);
        }

        // Live animated wind needle
        float wobbleDeg = MathF.Sin(_animTime * 2.6f) * MathF.Min(7f, _gust * 1.1f);
        float rad = Mathf.DegToRad(_directionDeg + wobbleDeg);
        Vector2 fwd = new(Mathf.Cos(rad), Mathf.Sin(rad));
        Vector2 perp = new(-fwd.Y, fwd.X);

        Color arrowColor = _speed <= 3.0f
            ? UiThemeFactory.InkMuted.Lightened(0.20f)
            : _speed <= 11.0f
                ? UiThemeFactory.AccentDraftBlue
                : UiThemeFactory.AccentAmber;

        // Subtle gust arc on outer perimeter
        if (_gust > 0.2f)
        {
            float spanRad = Mathf.DegToRad(Mathf.Clamp(_gust * 3.8f, 4f, 32f));
            DrawArc(c, outerR - 1.5f, rad - spanRad, rad + spanRad, 16,
                new Color(arrowColor.R, arrowColor.G, arrowColor.B, 0.55f), 2.2f, antialiased: true);
        }

        float lenNorm = Mathf.Clamp(_speed / 18.0f, 0.34f, 1.0f);
        float tipLen = outerR * (0.48f + 0.34f * lenNorm);
        float tailLen = outerR * 0.28f;

        Vector2 tailPos = c - fwd * tailLen;
        Vector2 tipPos = c + fwd * tipLen;
        Vector2 headBase = c + fwd * (tipLen - 9.5f);

        // Shaft
        DrawLine(tailPos, headBase, arrowColor, 2.0f, antialiased: true);

        // Crisp architectural arrowhead triangle
        Vector2[] headPts =
        [
            tipPos,
            headBase + perp * 4.5f,
            headBase - perp * 4.5f
        ];
        DrawColoredPolygon(headPts, arrowColor);

        // Center pivot cap
        DrawCircle(c, 3.0f, UiThemeFactory.GlassLight);
        DrawCircle(c, 1.4f, UiThemeFactory.InkDark);
    }

    private void DrawCenteredGlyph(Font font, int fontSize, string text, Vector2 center, Color col)
    {
        Vector2 sz = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize);
        Vector2 pos = new(center.X - sz.X * 0.5f, center.Y + sz.Y * 0.32f);
        DrawString(font, pos, text, HorizontalAlignment.Left, -1f, fontSize, col);
    }
}
