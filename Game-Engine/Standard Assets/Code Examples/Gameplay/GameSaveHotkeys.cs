#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;
using Game_Engine.Core.SaveSystem;

/// <summary>F5 saves slot 1, F9 loads it. Pair with <see cref="ISaveable"/> samples (Health, SimpleInventory).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class GameSaveHotkeys : Behavior
{
    [Persist] public int Slot { get; set; } = 1;
    [Persist] public KeyCode SaveKey { get; set; } = KeyCode.F5;
    [Persist] public KeyCode LoadKey { get; set; } = KeyCode.F9;

    public override void Update()
    {
        if (Input.GetKeyDown(SaveKey))
        {
            if (SaveManager.Save(Slot, "Playground"))
                Log.Info($"[GameSaveHotkeys] Saved slot {Slot}");
            else
                Log.Warning($"[GameSaveHotkeys] Save failed for slot {Slot}");
        }
        if (Input.GetKeyDown(LoadKey))
        {
            if (SaveManager.LoadIntoCurrentScene(Slot))
                Log.Info($"[GameSaveHotkeys] Loaded slot {Slot}");
            else
                Log.Warning($"[GameSaveHotkeys] Load failed for slot {Slot}");
        }
    }
}
