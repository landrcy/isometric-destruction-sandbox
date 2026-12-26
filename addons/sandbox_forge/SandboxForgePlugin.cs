#if TOOLS
using System;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Godot 4.6 C# EditorPlugin ("Sandbox Forge") adding a dedicated right-hand
/// EditorDock for authoring pieces/Voronoi fractures, materials, tool presets,
/// and elemental/studio atmosphere configs directly in res://data/.
/// Safe in headless (--headless) and non-editor builds.
/// </summary>
[Tool]
public partial class SandboxForgePlugin : EditorPlugin
{
    private EditorDock? _editorDock;
    private SandboxForgeDock? _dockContent;

    public override void _EnterTree()
    {
        if (!Engine.IsEditorHint() || SandboxForgeStore.IsHeadlessEnvironment())
        {
            return;
        }

        try
        {
            _dockContent = new SandboxForgeDock
            {
                Name = "SandboxForgeDock"
            };

            _editorDock = new EditorDock
            {
                Name = "SandboxForgeEditorDock",
                Title = "Sandbox Forge",
                LayoutKey = "sandbox_forge_dock",
                DefaultSlot = EditorDock.DockSlot.RightUl,
                IconName = "Tools",
                Closable = true,
                Global = true
            };
            _editorDock.AddChild(_dockContent);
            AddDock(_editorDock);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SandboxForgePlugin] Failed to attach Sandbox Forge dock: {ex.Message}");
            CleanupDock();
        }
    }

    public override void _ExitTree()
    {
        CleanupDock();
    }

    private void CleanupDock()
    {
        if (_dockContent != null && IsInstanceValid(_dockContent))
        {
            _dockContent.Shutdown();
        }

        if (_editorDock != null && IsInstanceValid(_editorDock))
        {
            try
            {
                RemoveDock(_editorDock);
            }
            catch
            {
                // Dock may not have been registered if startup aborted early.
            }
            _editorDock.QueueFree();
        }

        _dockContent = null;
        _editorDock = null;
    }
}
#endif
