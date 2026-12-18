#nullable enable
using System;
using System.IO;
using System.Threading;
using Game_Engine.Core;

namespace Game_Engine.Core.Networking
{
    /// <summary>CLI / config for a headless dedicated listen server.</summary>
    public sealed class DedicatedServerConfig
    {
        public string? BuildJsonPath { get; set; }
        public int Port { get; set; } = 7777;
        public string? Scene { get; set; }
        public string? SharedSecret { get; set; }
        public int MaxPlayers { get; set; } = 8;
        public bool RequireClientReady { get; set; }
        public float ReconnectGraceSeconds { get; set; } = 30f;
        public bool AdvertiseLan { get; set; } = true;
        public string LanGameName { get; set; } = "Dedicated Server";
        public bool EnableInterestFilter { get; set; }
        public float InterestRadius { get; set; } = 150f;
        public bool EnableHostMigration { get; set; }
        public double TickHz { get; set; } = 60.0;
    }

    /// <summary>
    /// Headless dedicated server: load build data, start <see cref="NetworkManager"/>, run
    /// <see cref="PlayerSimulation"/> without Avalonia/OpenGL. Used by <c>Engine.Player --dedicated</c>.
    /// </summary>
    public static class DedicatedServerHost
    {
        static volatile bool _stop;

        /// <summary>
        /// Parse dedicated-server flags from argv. Returns null when <c>--dedicated</c> / <c>--server</c> is absent.
        /// Recognized: <c>--port</c>, <c>--scene</c>, <c>--secret</c>, <c>--max-players</c>, <c>--ready</c>,
        /// <c>--no-lan</c>, <c>--lan-name</c>, <c>--grace</c>, <c>--interest</c>, <c>--migrate</c>, <c>--tick</c>,
        /// plus a positional <c>build.json</c> path.
        /// </summary>
        public static DedicatedServerConfig? TryParseArgs(string[] args)
        {
            if (args == null || args.Length == 0) return null;

            bool dedicated = false;
            var cfg = new DedicatedServerConfig();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--dedicated", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a, "--server", StringComparison.OrdinalIgnoreCase))
                {
                    dedicated = true;
                    continue;
                }
                if (string.Equals(a, "--fps", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (MatchFlag(a, "--port", args, ref i, out string? portStr)
                    && int.TryParse(portStr, out int port))
                {
                    cfg.Port = Math.Clamp(port, 1, 65535);
                    continue;
                }
                if (MatchFlag(a, "--scene", args, ref i, out string? scene))
                {
                    cfg.Scene = scene;
                    continue;
                }
                if (MatchFlag(a, "--secret", args, ref i, out string? secret))
                {
                    cfg.SharedSecret = secret;
                    continue;
                }
                if (MatchFlag(a, "--max-players", args, ref i, out string? maxStr)
                    && int.TryParse(maxStr, out int max))
                {
                    cfg.MaxPlayers = Math.Max(0, max);
                    continue;
                }
                if (MatchFlag(a, "--grace", args, ref i, out string? graceStr)
                    && float.TryParse(graceStr, out float grace))
                {
                    cfg.ReconnectGraceSeconds = Math.Max(0f, grace);
                    continue;
                }
                if (MatchFlag(a, "--interest", args, ref i, out string? irStr)
                    && float.TryParse(irStr, out float ir))
                {
                    cfg.EnableInterestFilter = true;
                    cfg.InterestRadius = Math.Max(1f, ir);
                    continue;
                }
                if (MatchFlag(a, "--lan-name", args, ref i, out string? lanName))
                {
                    cfg.LanGameName = lanName ?? cfg.LanGameName;
                    continue;
                }
                if (MatchFlag(a, "--tick", args, ref i, out string? tickStr)
                    && double.TryParse(tickStr, out double hz))
                {
                    cfg.TickHz = Math.Clamp(hz, 10.0, 240.0);
                    continue;
                }
                if (string.Equals(a, "--ready", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.RequireClientReady = true;
                    continue;
                }
                if (string.Equals(a, "--no-lan", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.AdvertiseLan = false;
                    continue;
                }
                if (string.Equals(a, "--migrate", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.EnableHostMigration = true;
                    continue;
                }
                if (!a.StartsWith("-", StringComparison.Ordinal) && File.Exists(a) && cfg.BuildJsonPath == null)
                    cfg.BuildJsonPath = Path.GetFullPath(a);
            }

            return dedicated ? cfg : null;
        }

        static bool MatchFlag(string arg, string name, string[] args, ref int i, out string? value)
        {
            value = null;
            if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) return false;
                value = args[++i];
                return true;
            }
            if (arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = arg[(name.Length + 1)..];
                return true;
            }
            return false;
        }

        /// <summary>
        /// Load assets, start the listen server, and run a headless simulation loop until Ctrl+C / quit.
        /// Returns process exit code (0 = clean).
        /// </summary>
        public static int Run(DedicatedServerConfig cfg)
        {
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));
            _stop = false;

            string? buildJson = cfg.BuildJsonPath;
            if (string.IsNullOrEmpty(buildJson) || !File.Exists(buildJson))
            {
                var exeDir = AppContext.BaseDirectory;
                var candidate = Path.Combine(exeDir, "Data", "build.json");
                if (File.Exists(candidate))
                    buildJson = candidate;
            }
            if (string.IsNullOrEmpty(buildJson) || !File.Exists(buildJson))
            {
                Console.Error.WriteLine("[Dedicated] Could not find Data/build.json. Pass its path or place it next to the executable.");
                return 1;
            }

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                _stop = true;
            };

            try
            {
                Log.Info($"[Dedicated] Loading build: {buildJson}");
                PlayerBootstrap.Load(buildJson);

                if (!string.IsNullOrWhiteSpace(cfg.SharedSecret))
                    NetworkSecurity.SharedSecret = cfg.SharedSecret.Trim();
                else
                    NetworkSecurity.Clear();

                NetworkManager.MaxPlayers = cfg.MaxPlayers;
                NetworkManager.ReconnectGraceSeconds = Math.Max(0f, cfg.ReconnectGraceSeconds);
                NetworkHostMigration.Enabled = cfg.EnableHostMigration;
                NetworkManager.DespawnOwnedRuntimeSpawnsOnDisconnect = true;

                if (cfg.EnableInterestFilter)
                {
                    NetworkInterest.EnableDistanceFilter(cfg.InterestRadius);
                    NetworkInterest.EnableClientVisibility();
                    NetworkInterest.EnableAoiEnterLeave();
                }

                string? scene = string.IsNullOrWhiteSpace(cfg.Scene) ? null : cfg.Scene.Trim();
                // Prefer CLI scene; else keep whatever startupScene build.json already loaded.
                if (scene != null && !SceneManager.IsSceneLoaded(scene))
                    NetworkJoinFlow.Host(cfg.Port, scene, cfg.RequireClientReady);
                else
                {
                    if (scene != null)
                        NetworkManager.ExpectedSceneName = scene;
                    NetworkManager.RequireClientReady = cfg.RequireClientReady;
                    NetworkManager.StartServer(cfg.Port);
                }

                LanDiscovery? lan = null;
                if (cfg.AdvertiseLan)
                {
                    lan = new LanDiscovery();
                    string advertiseScene = scene
                        ?? NetworkManager.ExpectedSceneName
                        ?? SceneManager.CurrentSceneName
                        ?? "";
                    lan.Advertise(
                        string.IsNullOrWhiteSpace(cfg.LanGameName) ? "Dedicated Server" : cfg.LanGameName,
                        cfg.Port,
                        players: 1,
                        maxPlayers: cfg.MaxPlayers > 0 ? cfg.MaxPlayers : 8,
                        scene: advertiseScene);
                }

                NetworkManager.OnPlayerConnected += peer =>
                {
                    Log.Info($"[Dedicated] Peer {peer.PeerId} connected.");
                    if (lan != null)
                    {
                        int peers = NetworkManager.Transport?.Peers.Count ?? 1;
                        lan.Advertise(
                            string.IsNullOrWhiteSpace(cfg.LanGameName) ? "Dedicated Server" : cfg.LanGameName,
                            cfg.Port,
                            players: Math.Max(1, peers),
                            maxPlayers: cfg.MaxPlayers > 0 ? cfg.MaxPlayers : 8,
                            scene: scene ?? NetworkManager.ExpectedSceneName ?? "");
                    }
                };
                NetworkManager.OnPlayerDisconnected += (peer, reason) =>
                    Log.Info($"[Dedicated] Peer {peer.PeerId} disconnected ({reason}).");

                var sim = new PlayerSimulation();
                sim.Start();

                // Background stdin commands: kick / ban / say / quit / status
                var cmdThread = new Thread(() => CommandLoop())
                {
                    IsBackground = true,
                    Name = "DedicatedServerCommands"
                };
                try { cmdThread.Start(); } catch { /* non-interactive hosts may lack a console */ }

                Log.Success($"[Dedicated] Listening on UDP {cfg.Port} (maxPlayers={cfg.MaxPlayers}). Commands: status | kick <id> | ban <id> | say <msg> | quit");

                double tickSeconds = 1.0 / Math.Max(10.0, cfg.TickHz);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                double next = 0;

                while (!_stop)
                {
                    lan?.Update();
                    double now = watch.Elapsed.TotalSeconds;
                    if (now < next)
                    {
                        int sleepMs = (int)Math.Clamp((next - now) * 1000.0, 0, 50);
                        if (sleepMs > 0) Thread.Sleep(sleepMs);
                        continue;
                    }
                    next = now + tickSeconds;

                    // Process deferred scene loads then tick (PlayerSimulation calls NetworkManager.Update).
                    sim.TickUpdate(1f, 1f, pointerCapturedOrOver: false);
                    sim.TickFixed();
                }

                lan?.Dispose();
                NetworkInterest.Disable();
                NetworkInterest.DisableClientVisibility();
                NetworkHostMigration.Enabled = false;
                if (NetworkManager.IsActive)
                    NetworkManager.Stop();
                Log.Info("[Dedicated] Stopped.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Dedicated] Fatal: {ex}");
                Log.Error(ex, "[Dedicated] Fatal");
                try { if (NetworkManager.IsActive) NetworkManager.Stop(); } catch { }
                return 2;
            }
        }

        static void CommandLoop()
        {
            try
            {
                while (!_stop)
                {
                    string? line = Console.ReadLine();
                    if (line == null) return;
                    line = line.Trim();
                    if (line.Length == 0) continue;

                    if (string.Equals(line, "quit", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(line, "exit", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(line, "stop", StringComparison.OrdinalIgnoreCase))
                    {
                        _stop = true;
                        return;
                    }

                    if (string.Equals(line, "status", StringComparison.OrdinalIgnoreCase))
                    {
                        int peers = NetworkManager.Transport?.Peers.Count ?? 0;
                        Console.WriteLine($"active={NetworkManager.IsActive} server={NetworkManager.IsServer} peers={peers} scene='{SceneManager.CurrentSceneName}' max={NetworkManager.MaxPlayers}");
                        continue;
                    }

                    if (line.StartsWith("kick ", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(line.AsSpan(5).Trim(), out int kickId))
                    {
                        Console.WriteLine(NetworkManager.KickPeer(kickId) ? $"kicked {kickId}" : $"kick failed {kickId}");
                        continue;
                    }

                    if (line.StartsWith("ban ", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(line.AsSpan(4).Trim(), out int banId))
                    {
                        Console.WriteLine(NetworkManager.BanPeer(banId) ? $"banned {banId}" : $"ban failed {banId}");
                        continue;
                    }

                    if (line.StartsWith("say ", StringComparison.OrdinalIgnoreCase))
                    {
                        string msg = line[4..].Trim();
                        if (msg.Length > 0)
                            NetworkChat.Send(msg);
                        continue;
                    }

                    Console.WriteLine("commands: status | kick <peerId> | ban <peerId> | say <text> | quit");
                }
            }
            catch
            {
                // stdin closed / redirected
            }
        }
    }
}
