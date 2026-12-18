#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;
using Game_Engine.Core.SaveSystem;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Host UI — start/stop via <see cref="NetworkJoinFlow"/>, optional LAN advertise, session ready,
    /// reconnect grace, host migration, shared-secret security, and chat lines in the console.
    /// </summary>
    public sealed class ServerHostController : Behavior
    {
        static int? _pendingSaveSlotAfterSceneLoad;

        [Persist] public int Port { get; set; } = 7777;
        [Persist] public int MaxPlayers { get; set; } = 8;
        [Persist] public bool AutoStartOnPlay { get; set; }

        [Persist] public string StartButtonName { get; set; } = "Start Server Button";
        [Persist] public string StopButtonName { get; set; } = "Stop Server Button";
        [Persist] public string StatusTextName { get; set; } = "Status Text";
        [Persist] public string SceneNameInputName { get; set; } = "Scene Name Input";
        [Persist] public string SaveSlotInputName { get; set; } = "Save Slot Input";
        [Persist] public string ConsoleTextName { get; set; } = "Console Text";

        [Persist] public int MaxConsoleLines { get; set; } = 40;

        /// <summary>Advertise this session on the LAN discovery port.</summary>
        [Persist] public bool AdvertiseLan { get; set; } = true;

        [Persist] public string LanGameName { get; set; } = "Game Server";

        /// <summary>Require clients to call ready after loading the play scene.</summary>
        [Persist] public bool RequireClientReady { get; set; }

        /// <summary>Seconds to keep owned spawns after disconnect for reclaim (0 = off).</summary>
        [Persist] public float ReconnectGraceSeconds { get; set; } = 30f;

        /// <summary>Enable listen-server host migration roster broadcasts.</summary>
        [Persist] public bool EnableHostMigration { get; set; }

        /// <summary>Optional shared secret (<see cref="NetworkSecurity"/>).</summary>
        [Persist] public string SharedSecret { get; set; } = "";

        /// <summary>Enable distance interest + client visibility helpers when hosting.</summary>
        [Persist] public bool EnableInterestFilter { get; set; }

        [Persist] public float InterestRadius { get; set; } = 150f;

        static ServerHostController()
        {
            SceneManager.SceneLoaded += OnGlobalSceneLoaded;
        }

        private Canvas? _canvas;
        private RectTransform? _startRt;
        private RectTransform? _stopRt;
        private UIText? _statusText;
        private UIText? _consoleText;
        private UIInputField? _sceneInput;
        private UIInputField? _saveSlotInput;
        private RectTransform? _sceneRt;
        private RectTransform? _slotRt;
        private bool _wasMouseDown;

        private readonly List<string> _consoleLines = new();
        private EventHandler<LogItem>? _logHandler;
        private LanDiscovery? _lan;
        private Action<int, string>? _chatHandler;

        public override void Start()
        {
            var root = gameObject;
            if (root == null) return;

            _canvas = GetComponent<Canvas>();

            var startGo = FindChild(root, StartButtonName);
            var stopGo = FindChild(root, StopButtonName);
            var statusGo = FindChild(root, StatusTextName);
            var consoleGo = FindChild(root, ConsoleTextName);
            var sceneGo = FindChild(root, SceneNameInputName);
            var slotGo = FindChild(root, SaveSlotInputName);

            _startRt = startGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _stopRt = stopGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _statusText = statusGo?.Behaviors.OfType<UIText>().FirstOrDefault();
            _consoleText = consoleGo?.Behaviors.OfType<UIText>().FirstOrDefault();
            _sceneInput = sceneGo?.Behaviors.OfType<UIInputField>().FirstOrDefault();
            _saveSlotInput = slotGo?.Behaviors.OfType<UIInputField>().FirstOrDefault();
            _sceneRt = sceneGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();
            _slotRt = slotGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();

            _logHandler = (_, item) => AppendConsole(item.ToString());
            Log.Logged += _logHandler;

            NetworkManager.OnPlayerConnected += OnPlayerConnected;
            NetworkManager.OnPlayerDisconnected += OnPlayerDisconnected;
            NetworkManager.OnAllClientsReady += OnAllReady;
            _chatHandler = (peer, msg) => AppendConsole($"[Chat P{peer}] {msg}");
            NetworkChat.OnMessage += _chatHandler;

            AppendConsole("[Server] Console ready. Set game scene / save slot, then Start Server.");

            if (AutoStartOnPlay && !NetworkManager.IsActive)
                TryStartServer();

            RefreshStatus();
        }

        public override void Update()
        {
            _lan?.Update();
            if (_canvas == null) return;

            bool mouseIsDown = Input.Input.GetMouse(MouseButton.Left);
            bool clicked = mouseIsDown && !_wasMouseDown;
            _wasMouseDown = mouseIsDown;

            RefreshStatus();

            if (!clicked) return;

            var vp = Input.Input.ViewportSize;
            if (vp.X <= 0 || vp.Y <= 0) return;

            var canvasRect = _canvas.GetCanvasRect(vp.X, vp.Y);
            float scale = _canvas.GetScaleFactor(vp.X, vp.Y);
            var mousePos = Input.Input.MousePosition;
            var canvasPoint = new Vector2(mousePos.X / scale, (vp.Y - mousePos.Y) / scale);

            // Focus the text boxes directly. A child label can steal the UI raycast,
            // which left the field unfocused so editor hotkeys ate letters and Backspace.
            if (_sceneInput != null && _sceneRt != null && _sceneRt.ContainsScreenPoint(canvasPoint, in canvasRect))
            {
                _sceneInput.Focus();
                return;
            }
            if (_saveSlotInput != null && _slotRt != null && _slotRt.ContainsScreenPoint(canvasPoint, in canvasRect))
            {
                _saveSlotInput.Focus();
                return;
            }

            if (_startRt != null && _startRt.ContainsScreenPoint(canvasPoint, in canvasRect))
            {
                if (!NetworkManager.IsActive)
                    TryStartServer();
                RefreshStatus();
                return;
            }

            if (_stopRt != null && _stopRt.ContainsScreenPoint(canvasPoint, in canvasRect))
            {
                TryStopServer();
                RefreshStatus();
            }
        }

        public override void OnDestroy()
        {
            NetworkManager.OnPlayerConnected -= OnPlayerConnected;
            NetworkManager.OnPlayerDisconnected -= OnPlayerDisconnected;
            NetworkManager.OnAllClientsReady -= OnAllReady;
            if (_chatHandler != null)
                NetworkChat.OnMessage -= _chatHandler;

            if (_logHandler != null)
                Log.Logged -= _logHandler;

            StopLan();
            if (NetworkManager.IsServer)
                NetworkJoinFlow.Leave();
        }

        private void TryStartServer()
        {
            if (!string.IsNullOrWhiteSpace(SharedSecret))
                NetworkSecurity.SharedSecret = SharedSecret.Trim();
            else
                NetworkSecurity.Clear();

            NetworkManager.ReconnectGraceSeconds = Math.Max(0f, ReconnectGraceSeconds);
            NetworkManager.MaxPlayers = Math.Max(0, MaxPlayers);
            NetworkHostMigration.Enabled = EnableHostMigration;

            if (EnableInterestFilter)
            {
                NetworkInterest.EnableDistanceFilter(InterestRadius);
                NetworkInterest.EnableClientVisibility();
                NetworkInterest.EnableAoiEnterLeave();
            }

            var scene = _sceneInput?.Text?.Trim() ?? "";
            var slotStr = _saveSlotInput?.Text?.Trim() ?? "";
            int? slot = int.TryParse(slotStr, out var si) ? si : null;

            NetworkJoinFlow.Host(Port, string.IsNullOrEmpty(scene) ? null : scene, RequireClientReady);

            if (AdvertiseLan)
            {
                _lan ??= new LanDiscovery();
                _lan.Advertise(
                    string.IsNullOrWhiteSpace(LanGameName) ? "Game Server" : LanGameName.Trim(),
                    Port,
                    players: 1,
                    maxPlayers: MaxPlayers > 0 ? MaxPlayers : 8,
                    scene: scene);
            }

            if (!string.IsNullOrEmpty(scene))
            {
                _pendingSaveSlotAfterSceneLoad = slot;
                Log.Info(slot.HasValue
                    ? $"[ServerHost] Game scene '{scene}' via NetworkJoinFlow; save slot {slot.Value} after load."
                    : $"[ServerHost] Game scene '{scene}' via NetworkJoinFlow.");
            }
            else if (slot.HasValue)
            {
                if (SaveManager.Load(slot.Value))
                    Log.Success($"[ServerHost] Applied save slot {slot.Value} in the current scene.");
                else
                    Log.Warning($"[ServerHost] Could not load save slot {slot.Value}.");
            }
        }

        private static void OnGlobalSceneLoaded(string sceneName)
        {
            if (_pendingSaveSlotAfterSceneLoad is not int slot)
                return;

            _pendingSaveSlotAfterSceneLoad = null;

            if (SaveManager.Load(slot))
                Log.Success($"[ServerHost] Applied save slot {slot} after loading scene '{sceneName}'.");
            else
                Log.Warning($"[ServerHost] Could not load save slot {slot} after scene '{sceneName}'.");
        }

        private void TryStopServer()
        {
            _pendingSaveSlotAfterSceneLoad = null;
            StopLan();
            NetworkInterest.Disable();
            NetworkInterest.DisableClientVisibility();
            NetworkHostMigration.Enabled = false;
            NetworkJoinFlow.Leave();
        }

        void StopLan()
        {
            _lan?.Dispose();
            _lan = null;
        }

        private void OnPlayerConnected(NetworkPeer peer)
        {
            Log.Info($"[Server] Peer {peer.PeerId} connected.");
            if (_lan != null && AdvertiseLan && NetworkManager.IsServer)
            {
                int peers = NetworkManager.Transport?.Peers.Count ?? 1;
                var scene = _sceneInput?.Text?.Trim() ?? NetworkManager.ExpectedSceneName;
                _lan.Advertise(
                    string.IsNullOrWhiteSpace(LanGameName) ? "Game Server" : LanGameName.Trim(),
                    Port,
                    players: Math.Max(1, peers),
                    maxPlayers: MaxPlayers > 0 ? MaxPlayers : 8,
                    scene: scene);
            }
        }

        private void OnPlayerDisconnected(NetworkPeer peer, string reason)
        {
            Log.Info($"[Server] Peer {peer.PeerId} disconnected ({reason}).");
        }

        private void OnAllReady()
        {
            Log.Success("[Server] All clients ready.");
        }

        private void AppendConsole(string line)
        {
            if (_consoleText == null) return;
            _consoleLines.Add(line);
            int max = Math.Max(8, MaxConsoleLines);
            while (_consoleLines.Count > max)
                _consoleLines.RemoveAt(0);
            _consoleText.Text = string.Join("\n", _consoleLines);
        }

        private void RefreshStatus()
        {
            if (_statusText == null) return;

            if (!NetworkManager.IsActive)
            {
                _statusText.Text = "Stopped - click Start to listen.";
                return;
            }

            int peers = NetworkManager.Transport?.Peers.Count ?? 0;
            int listenPort = NetworkManager.Transport?.LocalPort ?? Port;
            string extra = RequireClientReady ? " (awaiting ready)" : "";
            if (AdvertiseLan) extra += " LAN";
            if (NetworkSecurity.IsConfigured) extra += " sec";
            _statusText.Text = NetworkManager.IsServer
                ? $"Listening on UDP {listenPort} - {peers} peer(s){extra}."
                : "Networking active (not server).";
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
