#nullable enable
using System.Linq;
using System.Numerics;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Main-menu navigation — Play, Join (via <see cref="NetworkJoinFlow"/>), Settings, Quit.
    /// Optional LAN browse uses the first discovered game when <see cref="PreferLanDiscovery"/> is set.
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

        [Persist] public string JoinHost { get; set; } = "127.0.0.1";
        [Persist] public int JoinPort { get; set; } = 7777;

        /// <summary>When true, Join prefers the first LAN advertisement (falls back to JoinHost/JoinPort).</summary>
        [Persist] public bool PreferLanDiscovery { get; set; }

        /// <summary>Optional shared secret for <see cref="NetworkSecurity"/> (must match server).</summary>
        [Persist] public string JoinSharedSecret { get; set; } = "";

        /// <summary>Optional reconnect token from a prior session (<see cref="NetworkManager.LocalReconnectToken"/>).</summary>
        [Persist] public string ReconnectToken { get; set; } = "";

        /// <summary>Send client-ready after the play scene loads (session handshake).</summary>
        [Persist] public bool SendReadyAfterJoin { get; set; } = true;

        private GameObject? _mainMenuGroup;
        private GameObject? _settingsPanel;
        private RectTransform? _settingsBtnRT;
        private RectTransform? _backBtnRT;
        private RectTransform? _playBtnRT;
        private RectTransform? _joinBtnRT;
        private RectTransform? _quitBtnRT;
        private Canvas? _canvas;
        private bool _wasMouseDown;
        private bool _showingSettings;
        private LanDiscovery? _lan;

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

            _settingsBtnRT = settingsBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _backBtnRT = backBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _playBtnRT = playBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _joinBtnRT = joinBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _quitBtnRT = quitBtnGO?.Behaviors.OfType<RectTransform>().FirstOrDefault();

            _showingSettings = false;
            SetGroupVisible(_mainMenuGroup, true);
            SetGroupVisible(_settingsPanel, false);

            if (PreferLanDiscovery)
            {
                _lan = new LanDiscovery();
                _lan.Start();
            }
        }

        public override void OnDestroy()
        {
            _lan?.Dispose();
            _lan = null;
            base.OnDestroy();
        }

        public override void Update()
        {
            _lan?.Update();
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

            if (!_showingSettings)
            {
                if (_playBtnRT != null && _playBtnRT.ContainsScreenPoint(canvasPoint, in canvasRect))
                {
                    if (!string.IsNullOrWhiteSpace(PlaySceneName))
                        SceneManager.LoadScene(PlaySceneName);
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
                    var g = games[0];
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
