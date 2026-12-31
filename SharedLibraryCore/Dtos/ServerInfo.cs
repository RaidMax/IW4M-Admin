using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Data.Models;
using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Dtos
{
    public class ServerInfo
    {
        public string Name { get; set; }
        public int Port { get; set; }
        public string Map { get; set; }
        public string GameType { get; set; }

        /// <summary>Shown in place of the map and gametype, on the card of a network where they say nothing</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string StatusText { get; set; }
        public int ClientCount { get; set; }
        public bool IsInLobby { get; set; }
        public int MaxClients { get; set; }
        public int PrivateClientSlots { get; set; }
        public List<ChatInfo> ChatHistory { get; set; }
        public List<PlayerInfo> Players { get; set; }
        public List<Report> Reports { get; set; }
        public ClientHistoryInfo ClientHistory { get; set; }
        public string Id { get; set; }
        public bool Online { get; set; }
        public string ConnectProtocolUrl { get; set; }
        public string IPAddress { get; set; }
        public string ExternalIPAddress { get; set; }

        /// <summary>
        /// Port players connect to. Differs from <see cref="Port"/> for a server that is monitored at another one,
        /// and is null if it is not known. There is no <see cref="ConnectProtocolUrl"/> then.
        /// </summary>
        public int? JoinPort { get; set; }
        public bool IsPasswordProtected { get; set; }
        public string? ResolvedExternalIPAddress { get; set; }
        public string Endpoint => $"{IPAddress}:{Port}";

        [JsonIgnore]
        public double? LobbyZScore
        {
            get
            {
                if (Players == null)
                {
                    return null;
                }
                var valid = Players.Where(player => player.ZScore != null && player.ZScore != 0)
                    .ToList();

                if (!valid.Any())
                {
                    return null;
                }

                return Math.Round(valid.Select(player => player.ZScore.Value).Average(), 2);
            }
        }
        public Reference.Game Game { get; set; }
        public bool IsZombieServer { get; set; }
        public int? RoundNumber { get; set; }
        public double? RconRoundTripMs { get; set; }
        public double? GameLogIngestMs { get; set; }
        public string PerformanceBucket { get; set; }
    }
}
