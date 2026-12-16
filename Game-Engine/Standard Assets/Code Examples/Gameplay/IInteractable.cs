#nullable enable
using Game_Engine.Core;

/// <summary>Implemented by props/NPCs that respond to <see cref="InteractRay"/> / use actions.</summary>
public interface IInteractable
{
    void Interact(GameObject? actor);
}
