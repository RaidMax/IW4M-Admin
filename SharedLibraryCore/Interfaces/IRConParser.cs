using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static SharedLibraryCore.Server;

namespace SharedLibraryCore.Interfaces
{
    public interface IRConParser
    {
        /// <summary>
        ///     stores the RCon configuration
        /// </summary>
        IRConParserConfiguration Configuration { get; set; }

        /// <summary>
        ///     stores the game/client specific version (usually the value of the "version" DVAR)
        /// </summary>
        string Version { get; set; }

        /// <summary>
        ///     specifies the game name (usually the internal studio iteration ie: IW4, T5 etc...)
        /// </summary>
        Game GameName { get; set; }

        /// <summary>
        ///     indicates if the game supports generating a log path from DVAR retrieval
        ///     of fs_game, fs_basepath, g_log
        /// </summary>
        bool CanGenerateLogPath { get; set; }

        /// <summary>
        ///     specifies the name of the parser
        /// </summary>
        string Name { get; set; }

        /// <summary>
        ///     specifies the type of rcon engine
        ///     eg: COD, Source
        /// </summary>
        string RConEngine { get; set; }

        /// <summary>
        ///     indicates that the game does not log to the mods folder (when mod is loaded),
        ///     but rather always to the fs_basegame directory
        /// </summary>
        bool IsOneLog { get; set; }

        /// <summary>
        ///     retrieves the value of a given DVAR
        /// </summary>
        /// <typeparam name="T">type of DVAR expected (string, int, float etc...)</typeparam>
        /// <param name="connection">RCon connection to retrieve with</param>
        /// <param name="dvarName">name of DVAR</param>
        /// <param name="fallbackValue">default value to return if dvar retrieval fails</param>
        /// <param name="token"></param>
        /// <returns></returns>
        Task<Dvar<T>> GetDvarAsync<T>(IRConConnection connection, string dvarName, T fallbackValue = default,
            CancellationToken token = default);

        /// <summary>
        ///     set value of DVAR by name
        /// </summary>
        /// <param name="connection">RCon connection to use</param>
        /// <param name="dvarName">name of DVAR to set</param>
        /// <param name="dvarValue">value to set DVAR to</param>
        /// <param name="token"></param>
        /// <param name="onPacketSent">
        ///     optional callback invoked when the SET_DVAR packet is written to the wire.
        ///     See <see cref="IRConConnection.SendQueryAsync"/> for semantics.
        /// </param>
        /// <returns></returns>
        Task<bool> SetDvarAsync(IRConConnection connection, string dvarName, object dvarValue, CancellationToken token = default, Action<DateTime> onPacketSent = null);

        /// <summary>The signature plugins compiled against earlier versions call.</summary>
        Task<bool> SetDvarAsync(IRConConnection connection, string dvarName, object dvarValue, CancellationToken token) =>
            SetDvarAsync(connection, dvarName, dvarValue, token, null);

        /// <summary>
        ///     executes a console command on the server
        /// </summary>
        /// <param name="connection">RCon connection to use</param>
        /// <param name="command">console command to execute</param>
        /// <param name="token"></param>
        /// <returns></returns>
        Task<string[]> ExecuteCommandAsync(IRConConnection connection, string command, CancellationToken token = default);

        /// <summary>
        ///     get the list of connected clients from status response
        /// </summary>
        /// <param name="connection">RCon connection to use</param>
        /// <param name="token"></param>
        /// <returns>
        ///     <see cref="IStatusResponse" />
        /// </returns>
        Task<IStatusResponse> GetStatusAsync(IRConConnection connection, CancellationToken token = default);

        /// <summary>
        ///     retrieves a single client's userinfo key/value table (transmitted client settings such as
        ///     rate/snaps/com_maxfps) via the parser's configured dumpuser-style command. The command format
        ///     may reference {0} (slot number) or {1} (cleaned client name) — some titles only resolve by name.
        /// </summary>
        /// <param name="connection">RCon connection to use</param>
        /// <param name="clientNumber">slot number of the client to query</param>
        /// <param name="clientName">cleaned (color-stripped) name of the client, for name-based titles</param>
        /// <param name="token"></param>
        /// <returns>parsed key/value pairs, or null when the title/parser does not support the query
        ///     or the response could not be parsed</returns>
        Task<IReadOnlyDictionary<string, string>> GetClientUserInfoAsync(IRConConnection connection,
            int clientNumber, string clientName = null, CancellationToken token = default);

        /// <summary>
        ///     retrieves how a single client's game is set up: their userinfo without who they are and without
        ///     anything secret
        /// </summary>
        /// <param name="connection">RCon connection to use</param>
        /// <param name="clientNumber">slot number of the client to query</param>
        /// <param name="clientName">cleaned (color-stripped) name of the client</param>
        /// <param name="token"></param>
        /// <returns>key/value pairs, or null when there are none or the response is about someone else</returns>
        Task<IReadOnlyDictionary<string, string>> GetClientSettingsAsync(IRConConnection connection,
            int clientNumber, string clientName, CancellationToken token = default);

        /// <summary>
        ///     retrieves the value of given dvar key if it exists in the override dict
        ///     otherwise returns original
        /// </summary>
        /// <param name="dvarName">name of dvar key</param>
        /// <returns></returns>
        string GetOverrideDvarName(string dvarName);

        /// <summary>
        ///     retrieves the configuration value of a dvar key for
        ///     games that do not support the given dvar
        /// </summary>
        /// <param name="dvarName">dvar key name</param>
        /// <returns></returns>
        T GetDefaultDvarValue<T>(string dvarName);

        /// <summary>
        ///     determines the amount of time to wait for the command to respond
        /// </summary>
        /// <param name="command">name of command being executed</param>
        /// <returns></returns>
        TimeSpan? OverrideTimeoutForCommand(string command);
    }
}
