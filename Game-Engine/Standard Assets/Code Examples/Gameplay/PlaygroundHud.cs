#nullable enable
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;

/// <summary>
/// HUD for the 2D Playground: health readout, pause menu, damage / heal / pickup buttons, Main Menu.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class PlaygroundHud : Behavior
{
    [Persist] public string StatusTextName { get; set; } = "Status Text";
    [Persist] public string PauseMenuName { get; set; } = "Pause Menu";
    [Persist] public string DamageButtonName { get; set; } = "Damage Button";
    [Persist] public string HealButtonName { get; set; } = "Heal Button";
    [Persist] public string PickupButtonName { get; set; } = "Pickup Button";
    [Persist] public string ResumeButtonName { get; set; } = "Resume Button";
    [Persist] public string MenuButtonName { get; set; } = "Menu Button";
    [Persist] public string MenuSceneName { get; set; } = "Main Menu";

    UIText? _status;
    Health? _health;
    SimpleInventory? _inv;
    bool _wired;

    public override void Start()
    {
        _status = FindText(StatusTextName);
        _health = SceneQuery.FindBehaviors<Health>().FirstOrDefault();
        _inv = SceneQuery.FindBehaviors<SimpleInventory>().FirstOrDefault();
        WireButtons();
        var pause = SamplePauseMenu();
        if (pause != null) pause.Enabled = false;
    }

    public override void Update()
    {
        if (!_wired) WireButtons();
        if (_status != null)
        {
            float hp = _health?.Current ?? 0f;
            float max = _health?.MaxHealth ?? 0f;
            int coins = _inv?.GetCount("coin") ?? 0;
            string pause = GameplayPause.IsPaused ? "PAUSED" : "PLAY";
            _status.Text = $"{pause}  HP {hp:0}/{max:0}  coins {coins}  |  WASD move  P pause  F5 save  F9 load  Tab focus UI";
        }

        if (Input.GetKeyDown(KeyCode.H) && _health != null && !GameplayPause.IsPaused)
            _health.ApplyDamage(10f);
    }

    void WireButtons()
    {
        Bind(DamageButtonName, () => _health?.ApplyDamage(10f));
        Bind(HealButtonName, () => _health?.Heal(10f));
        Bind(PickupButtonName, () => _inv?.ReceivePickup("coin", 1));
        Bind(ResumeButtonName, () =>
        {
            GameplayPause.SetPaused(false);
            var menu = SamplePauseMenu();
            if (menu != null) menu.Enabled = false;
        });
        Bind(MenuButtonName, () =>
        {
            GameplayPause.SetPaused(false);
            if (!string.IsNullOrWhiteSpace(MenuSceneName))
                SceneManager.LoadSceneAsync(MenuSceneName);
        });
        _wired = true;
    }

    static void Bind(string name, System.Action click)
    {
        var go = SampleHelpersFind(name);
        var btn = go?.Behaviors.OfType<UIButton>().FirstOrDefault();
        if (btn == null) return;
        btn.OnClick += click;
    }

    GameObject? SamplePauseMenu()
        => string.IsNullOrWhiteSpace(PauseMenuName) ? null : SampleHelpersFind(PauseMenuName);

    static GameObject? SampleHelpersFind(string name)
    {
        foreach (var root in SceneService.Root)
        {
            var f = FindRecursive(root, name);
            if (f != null) return f;
        }
        return null;
    }

    static GameObject? FindRecursive(GameObject go, string name)
    {
        if (string.Equals(go.Name, name, System.StringComparison.OrdinalIgnoreCase))
            return go;
        foreach (var c in go.Children)
        {
            var f = FindRecursive(c, name);
            if (f != null) return f;
        }
        return null;
    }

    static UIText? FindText(string name)
    {
        var go = SampleHelpersFind(name);
        return go?.Behaviors.OfType<UIText>().FirstOrDefault();
    }
}
