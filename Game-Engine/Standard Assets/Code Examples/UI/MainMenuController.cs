#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Game_Engine.Core;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Main-menu navigation — Play, Join (via <see cref="NetworkJoinFlow"/>), Settings, Quit.
    /// Optional LAN lobby list (<see cref="PreferLanDiscovery"/>) with next/prev selection.
    /// </summary>
    public sealed class MainMenuController : Behavior
    {
        [Persist] public string MainMenuGroupName { get; set; } = "Main Menu Group";
        [Persist] public string SettingsPanelName { get; set; } = "Settings Panel";
        [Persist] public string SettingsButtonName { get; set; } = "Settings Button";
        [Persist] public string BackButtonName { get; set; } = "Back Button";
        [Persist] public string PlayButtonName { get; set; } = "Play Button";
        [Persist] public string JoinButtonName { get; set; } = "Join Button";
        [Persist] public string QuitButtonName { get; set; } = "Quit Button";

        /// <summary>
        /// Play: load immediately. Join: passed to <see cref="NetworkJoinFlow.Join"/> (loads after connect + sends ready).
        /// </summary>
        [Persist] public string PlaySceneName { get; set; } = "";

        /// <summary>When true, Play uses <see cref="SceneManager.LoadSceneAsync"/> (parse on a worker thread).</summary>
        [Persist] public bool UseAsyncLoad { get; set; } = true;

        [Persist] public string JoinHost { get; set; } = "127.0.0.1";
        [Persist] public int JoinPort { get; set; } = 7777;

        /// <summary>When true, browse LAN games and Join uses the selected lobby entry (falls back to JoinHost/JoinPort).</summary>
        [Persist] public bool PreferLanDiscovery { get; set; }

        /// <summary>Optional UIText showing the LAN lobby list (enable <see cref="PreferLanDiscovery"/>).</summary>
        [Persist] public string LobbyListTextName { get; set; } = "Lobby List";

        [Persist] public string LobbyPrevButtonName { get; set; } = "Lobby Prev Button";
        [Persist] public string LobbyNextButtonName { get; set; } = "Lobby Next Button";

        /// <summary>Optional shared secret for <see cref="NetworkSecurity"/> (must match server).</summary>
        [Persist] public string JoinSharedSecret { get; set; } = "";

        /// <summary>Optional reconnect token from a prior session (<see cref="NetworkManager.LocalReconnectToken"/>).</summary>
        [Persist] public string ReconnectToken { get; set; } = "";

        /// <summary>Send client-ready after the play scene loads (session handshake).</summary>
        [Persist] public bool SendReadyAfterJoin { get; set; } = true;

        /// <summary>
        /// Translate the menu labels through <see cref="Localization"/> (keys <c>menu.*</c> / <c>settings.*</c>,
        /// sample table: Standard Assets/Localization/MainMenu.strings.csv). Labels keep their scene text when a key is missing.
        /// </summary>
        [Persist] public bool Localize { get; set; } = true;

        /// <summary>Optional button that cycles <see cref="Localization.AvailableLanguages"/> (saved as the player's choice).</summary>
        [Persist] public string LanguageButtonName { get; set; } = "Language Button";

        /// <summary>Optional UIText showing the current language (key <c>menu.language</c>).</summary>
        [Persist] public string LanguageLabelName { get; set; } = "Language Label";

        /// <summary>Keyboard shortcut that cycles the language (also works without a language button).</summary>
        [Persist] public KeyCode LanguageHotkey { get; set; } = KeyCode.L;

        /// <summary>Scene object name → localization key for the stock Main Menu labels.</summary>
        static readonly (string ObjectName, string Key)[] s_labelKeys =
        {
            ("Title Text", "menu.title"),
            ("Play Label", "menu.play"),
            ("Join Label", "menu.join"),
            ("Lobby List", "menu.lobby_searching"),
            ("Lobby Prev Label", "menu.prev"),
            ("Lobby Next Label", "menu.next"),
            ("Settings Label", "menu.settings"),
            ("Quit Label", "menu.quit"),
            ("Language Label", "menu.language"),
            ("Settings Title", "settings.title"),
            ("Master Volume Label", "settings.master_volume"),
            ("SFX Volume Label", "settings.sfx_volume"),
            ("Mouse Sensitivity Label", "settings.mouse_sensitivity"),
            ("Fullscreen Label", "settings.fullscreen"),
            ("VSync Label", "settings.vsync"),
            ("Back Label", "settings.back"),
        };

        private readonly List<(UIText Text, string Key, string Original)> _localizedLabels = new List<(UIText, string, string)>();
        private Action<string>? _onLanguageChanged;
        private RectTransform? _languageBtnRT;

        private GameObject? _mainMenuGroup;
        private GameObject? _settingsPanel;
        private RectTransform? _settingsBtnRT;
        private RectTransform? _backBtnRT;
        private RectTransform? _playBtnRT;
        private RectTransform? _joinBtnRT;
        private RectTransform? _quitBtnRT;
        private RectTransform? _lobbyPrevRT;
        private RectTransform? _lobbyNextRT;
        private UIText? _lobbyListText;
        private Canvas? _canvas;
        private bool _wasMouseDown;
        private bool _showingSettings;
        private LanDiscovery? _lan;
        private int _lobbyIndex;
        private float _lobbyRefreshAccum;

        public override void Start()
        {
            var root = gameObject;
            if (root == null) return;

            _canvas = GetComponent<Canvas>();
            _mainMenuGroup = FindChild(root, MainMenuGroupName);
            _settingsPanel = FindChild(root, SettingsPanelName);

            var settingsBtnGO = FindChild(root, SettingsButtonName);
            var backBtnGO = FindChild(root, BackButtonName);
            var playBtnGO = FindChild(root, PlayButtonName);
            var joinBtnGO = FindChild(root, JoinButtonName);
            var quitBtnGO = FindChild(root, QuitButtonName);
            var lobbyPrevGO = FindChild(root, LobbyPrevButtonName);
            var lobbyNextGO = FindChild(root, LobbyNextButtonName);
            var lobbyListGO = FindChild(root, LobbyListTextName);

            _settingsBtnRT = settingsBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _backBtnRT = backBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _playBtnRT = playBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _joinBtnRT = joinBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _quitBtnRT = quitBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _lobbyPrevRT = lobbyPrevGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _lobbyNextRT = lobbyNextGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _lobbyListText = lobbyListGO?.Behaviors.OfType<UIText>().FirstOrDefault();
            _languageBtnRT = FindChild(root, LanguageButtonName)?.Behaviors.OfType<RectTransform>().FirstOrDefault();

            SetupLocalization(root);

            _showingSettings = false;
            SetGroupVisible(_mainMenuGroup, true);
            SetGroupVisible(_settingsPanel, false);

            if (PreferLanDiscovery)
            {
                _lan = new LanDiscovery();
                _lan.Start();
                RefreshLobbyList(force: true);
            }
        }

        public override void OnDestroy()
        {
            if (_onLanguageChanged != null)
            {
                Localization.LanguageChanged -= _onLanguageChanged;
                _onLanguageChanged = null;
            }
            _lan?.Dispose();
            _lan = null;
            base.OnDestroy();
        }

        void SetupLocalization(GameObject root)
        {
            _localizedLabels.Clear();
            if (!Localize) return;

            foreach (var (objectName, key) in s_labelKeys)
            {
                var go = FindChild(root, objectName);
                if (go == null) continue;
                // A LocalizedText component on the label already does the job.
                if (go.Behaviors.OfType<LocalizedText>().Any()) continue;
                var text = go.Behaviors.OfType<UIText>().FirstOrDefault();
                if (text != null) _localizedLabels.Add((text, key, text.Text ?? ""));
            }

            if (_onLanguageChanged == null)
            {
                _onLanguageChanged = _ => ApplyLocalization();
                Localization.LanguageChanged += _onLanguageChanged;
            }
            ApplyLocalization();
        }

        void ApplyLocalization()
        {
            foreach (var (text, key, original) in _localizedLabels)
                text.Text = Localization.Get(key, original);
            if (_lan != null) RefreshLobbyList(force: true);
        }

        /// <summary>Switch to the next available language and remember it for the next launch.</summary>
        public void CycleLanguage()
        {
            string lang = Localization.CycleLanguage();
            Log.Info($"[MainMenuController] Language → {lang} ({Localization.GetDisplayName(lang)}).");
        }


        public override void Update()
        {
            _lan?.Update();
            if (PreferLanDiscovery && _lan != null)
            {
                _lobbyRefreshAccum += Time.deltaTime;
                if (_lobbyRefreshAccum >= 0.5f)
                {
                    _lobbyRefreshAccum = 0f;
                    RefreshLobbyList(force: false);
                }
            }

            if (Localize && LanguageHotkey != KeyCode.None && Input.Input.GetKeyDown(LanguageHotkey))
                CycleLanguage();

            if (_canvas == null) return;

            bool mouseIsDown = Input.Input.GetMouse(MouseButton.Left);
            bool clicked = mouseIsDown && !_wasMouseDown;
            _wasMouseDown = mouseIsDown;

            if (!clicked) return;

            var vp = Input.Input.ViewportSize;
            if (vp.X <= 0 || vp.Y <= 0) return;

            var canvasRect = _canvas.GetCanvasRect(vp.X, vp.Y);
            float scale = _canvas.GetScaleFactor(vp.X, vp.Y);

            var mousePos = Input.Input.MousePosition;
            var canvasPoint = new Vector2(mousePos.X / scale, (vp.Y - mousePos.Y) / scale);

            if (_languageBtnRT != null && _languageBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
            {
                CycleLanguage();
                return;
            }

            if (!_showingSettings)
            {
                if (_lobbyPrevRT != null && _lobbyPrevRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    _lobbyIndex--;
                    RefreshLobbyList(force: true);
                    return;
                }
                if (_lobbyNextRT != null && _lobbyNextRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    _lobbyIndex++;
                    RefreshLobbyList(force: true);
                    return;
                }

                if (_playBtnRT != null && _playBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    if (!string.IsNullOrWhiteSpace(PlaySceneName))
                    {
                        if (UseAsyncLoad) SceneManager.LoadSceneAsync(PlaySceneName);
                        else SceneManager.LoadScene(PlaySceneName);
                    }
                    else
                        Log.Warning("[MainMenuController] Play button clicked but no PlaySceneName is set.");
                    return;
                }

                if (_joinBtnRT != null && _joinBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    TryJoin();
                    return;
                }

                if (_settingsBtnRT != null && _settingsBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    _showingSettings = true;
                    SetGroupVisible(_mainMenuGroup, false);
                    SetGroupVisible(_settingsPanel, true);
                    return;
                }

                if (_quitBtnRT != null && _quitBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    Log.Info("[MainMenuController] Quit button clicked.");
#if !DEBUG
                    System.Environment.Exit(0);
#endif
                    return;
                }
            }
            else
            {
                if (_backBtnRT != null && _backBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    _showingSettings = false;
                    SetGroupVisible(_mainMenuGroup, true);
                    SetGroupVisible(_settingsPanel, false);
                }
            }
        }

        void RefreshLobbyList(bool force)
        {
            if (_lobbyListText == null || _lan == null) return;
            IReadOnlyList<LanGameInfo> games = _lan.Games;
            if (games.Count == 0)
            {
                _lobbyIndex = 0;
                _lobbyListText.Text = Localize ? Localization.Get("menu.lobby_none", "LAN: (no games found)") : "LAN: (no games found)";
                return;
            }

            if (_lobbyIndex < 0) _lobbyIndex = games.Count - 1;
            if (_lobbyIndex >= games.Count) _lobbyIndex = 0;

            var sb = new StringBuilder();
            string header = Localize
                ? Localization.Format("menu.lobby_header", games.Count)
                : $"LAN lobbies ({games.Count}) — Join uses [*]:";
            if (header == "menu.lobby_header") header = $"LAN lobbies ({games.Count}) — Join uses [*]:";
            sb.AppendLine(header);
            for (int i = 0; i < games.Count; i++)
            {
                var g = games[i];
                string mark = i == _lobbyIndex ? "[*]" : "[ ]";
                sb.AppendLine($"{mark} {g.Name}  {g.Host}:{g.Port}  {g.Players}/{g.MaxPlayers}  {g.Scene}");
            }
            string text = sb.ToString().TrimEnd();
            if (force || !string.Equals(_lobbyListText.Text, text, StringComparison.Ordinal))
                _lobbyListText.Text = text;
        }

        void TryJoin()
        {
            if (NetworkManager.IsActive)
            {
                Log.Warning("[MainMenuController] Join ignored — networking already active.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(JoinSharedSecret))
                NetworkSecurity.SharedSecret = JoinSharedSecret.Trim();

            string host = string.IsNullOrWhiteSpace(JoinHost) ? "127.0.0.1" : JoinHost.Trim();
            int port = JoinPort;
            string? scene = string.IsNullOrWhiteSpace(PlaySceneName) ? null : PlaySceneName.Trim();

            if (PreferLanDiscovery && _lan != null)
            {
                var games = _lan.Games;
                if (games.Count > 0)
                {
                    if (_lobbyIndex < 0 || _lobbyIndex >= games.Count)
                        _lobbyIndex = 0;
                    var g = games[_lobbyIndex];
                    host = g.Host;
                    port = g.Port;
                    if (string.IsNullOrWhiteSpace(scene) && !string.IsNullOrWhiteSpace(g.Scene))
                        scene = g.Scene;
                    Log.Info($"[MainMenuController] LAN join → {g.Name} at {host}:{port}");
                }
                else
                    Log.Warning("[MainMenuController] PreferLanDiscovery set but no LAN games found; using JoinHost/JoinPort.");
            }

            string? reclaim = string.IsNullOrWhiteSpace(ReconnectToken) ? null : ReconnectToken.Trim();
            NetworkJoinFlow.Join(host, port, scene, SendReadyAfterJoin, reclaim);
            Log.Info($"[MainMenuController] Join via NetworkJoinFlow → {host}:{port} scene='{scene}'.");
        }

        private static void SetGroupVisible(GameObject? go, bool visible)
        {
            if (go == null) return;
            foreach (var b in go.Behaviors)
            {
                if (b is UIElement e)
                    e.Enabled = visible;
            }
            foreach (var child in go.Children)
                SetGroupVisible(child, visible);
        }

        private static GameObject? FindChild(GameObject? parent, string name)
        {
            if (parent == null) return null;
            foreach (var child in parent.Children)
            {
                if (child.Name == name) return child;
                var found = FindChild(child, name);
                if (found != null) return found;
            }
            return null;
        }
    }
}
