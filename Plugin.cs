using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Database.Models;

namespace SharedBanListPlugin
{
    public class SharedBanListPlugin : IPlugin
    {
        public string Name => "SharedBanListPlugin";
        public float Version => 2.1f;
        public string Author => "Draakoor";

        private readonly HttpClient _httpClient;
        private readonly string _apiEndpoint;
        private readonly string _banMethod;
        private readonly bool _logNullClients;
        private readonly object _fetchLock = new();
        private Task<BanList>? _pendingFetch;
        private readonly PeriodicTimer _syncTimer = new(TimeSpan.FromMinutes(1));
        private Task _syncTask = Task.CompletedTask;
        private (int Count, int Skipped)? _lastSummary;
        private readonly string _configPath = Path.Combine(Utilities.OperatingDirectory, "Configuration", "sharedbanlist.json");
        private readonly string _oldConfigPath = Path.Combine(Utilities.OperatingDirectory, "Plugins", "SharedBanList", "config.json");

        public class PluginConfig
        {
            public string ApiEndpoint { get; set; } = "https://hsngaming.de/api/api.php";
            public string ApiKey { get; set; } = "";
            public string BanMethod { get; set; } = "kick"; // Options: banclient, kick, ipban
            public bool LogNullClients { get; set; } = false; // Toggle logging of null clients
        }

        public SharedBanListPlugin() : this(null, new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
        {
        }

        internal SharedBanListPlugin(PluginConfig? config, HttpClient httpClient)
        {
            config ??= LoadOrGenerateConfig();
            _httpClient = httpClient;
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
            _apiEndpoint = config.ApiEndpoint;
            _banMethod = config.BanMethod;
            _logNullClients = config.LogNullClients;
        }

        private PluginConfig LoadOrGenerateConfig()
        {
            try
            {
                // Check for old config path and warn if it exists
                if (File.Exists(_oldConfigPath))
                {
                    Console.WriteLine($"Warning: Old config file detected at {_oldConfigPath}. Please move it to {_configPath} and update to the new format.");
                }

                // If config exists, load it
                if (File.Exists(_configPath))
                {
                    string json = File.ReadAllText(_configPath);
                    var config = JsonSerializer.Deserialize<PluginConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (config == null)
                    {
                        Console.WriteLine($"Failed to deserialize config at {_configPath}: Result is null. Generating default config.");
                        return GenerateDefaultConfig();
                    }
                    return config;
                }

                // Config doesn't exist, generate it
                Console.WriteLine($"Config file not found at {_configPath}. Generating default config.");
                return GenerateDefaultConfig();
            }
            catch (JsonException ex)
            {
                Console.WriteLine($"Failed to parse config at {_configPath}: {ex.Message} at Line {ex.LineNumber}, Position {ex.BytePositionInLine}. Generating default config.");
                return GenerateDefaultConfig();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to load config at {_configPath}: {ex.Message}. Generating default config.");
                return GenerateDefaultConfig();
            }
        }

        private PluginConfig GenerateDefaultConfig()
        {
            var defaultConfig = new PluginConfig();
            try
            {
                // Ensure Configuration directory exists
                string configDir = Path.GetDirectoryName(_configPath)!;
                if (!Directory.Exists(configDir))
                {
                    Directory.CreateDirectory(configDir);
                    Console.WriteLine($"Created Configuration directory at {configDir}.");
                }

                // Write default config to file
                string json = JsonSerializer.Serialize(defaultConfig, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_configPath, json);
                Console.WriteLine($"Generated default config at {_configPath}.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to generate config at {_configPath}: {ex.Message}. Using default values.");
            }
            return defaultConfig;
        }

        public Task OnLoadAsync(IManager manager)
        {
            _syncTask = RunSyncLoopAsync(manager);
            Console.WriteLine($"SharedBanListPlugin {Version.ToString("0.0", CultureInfo.InvariantCulture)} loaded. Ban method: {_banMethod}, LogNullClients: {_logNullClients}");
            return Task.CompletedTask;
        }

        public async Task OnUnloadAsync()
        {
            _syncTimer.Dispose();
            await _syncTask;
            _httpClient.Dispose();
            Console.WriteLine("SharedBanListPlugin unloaded.");
        }

        public Task OnEventAsync(GameEvent e, Server server)
        {
            if (e.Type == GameEvent.EventType.Ban)
            {
                return OnClientBannedAsync(e, server);
            }
            if (e.Type == GameEvent.EventType.Unban)
            {
                return OnClientUnbannedAsync(e, server);
            }
            if (e.Type == GameEvent.EventType.Connect)
            {
                return OnClientConnectAsync(e, server);
            }
            return Task.CompletedTask;
        }

        public Task OnTickAsync(Server server)
        {
            return Task.CompletedTask; // Not used in this plugin
        }

        private async Task OnClientBannedAsync(GameEvent e, Server server)
        {
            if (e.Target == null)
            {
                if (_logNullClients)
                    Console.WriteLine("OnClientBannedAsync: Target client is null. Skipping ban submission.");
                return;
            }

            if (IsBot(e.Target) || string.IsNullOrEmpty(e.Target.IPAddressString))
            {
                Console.WriteLine("OnClientBannedAsync: Skipping bot or target without an IP address.");
                return;
            }

            var ban = new
            {
                PlayerId = e.Target.NetworkId.ToString(CultureInfo.InvariantCulture),
                PlayerName = e.Target.Name ?? "Unknown",
                Reason = e.Data?.ToString() ?? "No reason provided",
                Timestamp = DateTime.UtcNow.ToString("o"),
                Server = server.ToString(),
                IpAddress = e.Target.IPAddressString
            };

            using var content = new StringContent(JsonSerializer.Serialize(ban), Encoding.UTF8, "application/json");

            try
            {
                using var response = await _httpClient.PostAsync(_apiEndpoint, content);
                response.EnsureSuccessStatusCode();
                Console.WriteLine($"Ban for {ban.PlayerName} sent to shared ban list.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to send ban to shared ban list for {ban.PlayerName}: {ex.Message}");
            }
        }

        private async Task OnClientUnbannedAsync(GameEvent e, Server server)
        {
            if (e.Target == null)
            {
                if (_logNullClients)
                    Console.WriteLine("OnClientUnbannedAsync: Target client is null. Skipping unban submission.");
                return;
            }

            if (IsBot(e.Target) || string.IsNullOrEmpty(e.Target.IPAddressString))
            {
                Console.WriteLine("OnClientUnbannedAsync: Skipping bot or target without an IP address.");
                return;
            }

            var playerId = e.Target.NetworkId.ToString(CultureInfo.InvariantCulture);
            var playerName = e.Target.Name ?? "Unknown";

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, $"{_apiEndpoint}?player_id={Uri.EscapeDataString(playerId)}");
                using var response = await _httpClient.SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    var responseBody = await response.Content.ReadAsStringAsync();
                    Console.WriteLine($"Failed to unban player {playerName} from shared ban list: Response status code {(int)response.StatusCode} ({response.ReasonPhrase}). Response: {responseBody}");
                    return;
                }

                Console.WriteLine($"Player {playerName} unbanned from shared ban list.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to unban player {playerName} from shared ban list: {ex.Message}");
            }
        }

        private async Task OnClientConnectAsync(GameEvent e, Server server)
        {
            // IW4MAdmin raises Connect with Origin and normally leaves Target unset.
            var client = e.Origin ?? e.Target;
            if (client == null)
            {
                if (_logNullClients)
                    Console.WriteLine("OnClientConnectAsync: No connecting client.");
                return;
            }

            try
            {
                if (IsBot(client))
                    return;

                var bans = await FetchBansAsync();
                await CheckClientAsync(server, client, bans);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to check shared bans on connect: {ex.Message}");
            }
        }

        private Task<BanList> FetchBansAsync()
        {
            // Share only in-flight reads during a burst of connections. Never cache an old ban after an unban.
            lock (_fetchLock)
            {
                if (_pendingFetch == null || _pendingFetch.IsCompleted)
                    _pendingFetch = DownloadBansAsync();
                return _pendingFetch;
            }
        }

        private async Task<BanList> DownloadBansAsync()
        {
            using var response = await _httpClient.GetAsync(_apiEndpoint);
            response.EnsureSuccessStatusCode();
            return BanList.Parse(await response.Content.ReadAsStringAsync());
        }

        private async Task RunSyncLoopAsync(IManager manager)
        {
            while (await _syncTimer.WaitForNextTickAsync())
                await SyncBansAsync(manager);
        }

        internal async Task SyncBansAsync(IManager manager)
        {
            try
            {
                var bans = await FetchBansAsync();
                var summary = (bans.Count, bans.Skipped);
                if (summary != _lastSummary)
                {
                    Console.WriteLine($"SharedBanListPlugin: {bans.Count} unique bans loaded, {bans.Skipped} invalid entries skipped.");
                    _lastSummary = summary;
                }

                if (bans.Count == 0)
                    return;

                foreach (var server in manager.GetServers())
                {
                    foreach (var client in server.GetClientsAsList())
                        await CheckClientAsync(server, client, bans);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to sync bans: {ex.Message}");
            }
        }

        private async Task CheckClientAsync(Server server, EFClient client, BanList bans)
        {
            if (!client.IsIngame || client.State != EFClient.ClientState.Connected || IsBot(client))
                return;

            var ip = _banMethod == "ipban" ? client.IPAddressString : null;
            var ban = bans.Find(client.NetworkId, ip);
            // The player may have left or the slot may have been reused during the HTTP request.
            if (ban == null || !server.GetClientsAsList().Any(current => ReferenceEquals(current, client)))
                return;

            try
            {
                var reason = FormatReason(ban.Reason);
                switch (_banMethod)
                {
                    case "banclient":
                        await server.ExecuteCommandAsync($"banclient {client.TemporalClientNumber} {reason}");
                        break;
                    case "ipban" when !string.IsNullOrEmpty(ip) && ip == ban.IpAddress:
                        await server.ExecuteCommandAsync($"ban {ip} {reason}");
                        break;
                    default:
                        // Let the game-specific parser select the kick command and slot.
                        // For an ID match with a stale IP, never ban an unrelated address.
                        client.Kick(reason, server.AsConsoleClient());
                        break;
                }
                Console.WriteLine($"SharedBanListPlugin: Requested enforcement for client #{client.ClientId}.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to enforce shared ban for client #{client.ClientId}: {ex.Message}");
            }
        }

        private static string FormatReason(string? reason)
        {
            // Keep reasons supplied by other servers on one command line.
            var text = new string((reason ?? "").Where(c => !char.IsControl(c) && c is not ';' and not '"' and not '\\')
                .Take(160).ToArray()).Trim();
            return "SharedBanList: " + (text.Length == 0 ? "No reason provided" : text);
        }

        private static bool IsBot(EFClient client) => client.NetworkId == 0 || client.IsBot;
    }
}
