#nullable enable
using System.Threading.Tasks;

namespace Game_Engine.Views;

/// <summary>
/// A dock panel editing a document that can be unsaved. The main window asks Save / Don't Save / Cancel
/// before the tab or the editor closes.
/// </summary>
public interface IUnsavedChangesPanel
{
    bool HasUnsavedChanges { get; }

    /// <summary>Shown in the prompt, e.g. "Blueprint 'Door.blueprint'".</summary>
    string UnsavedDocumentName { get; }

    /// <summary>Save (may show a Save As dialog). Returns false when the user cancelled or saving failed.</summary>
    Task<bool> SaveUnsavedChangesAsync();
}
