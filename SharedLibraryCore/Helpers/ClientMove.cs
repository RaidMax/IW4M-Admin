using SharedLibraryCore.Database.Models;

namespace SharedLibraryCore.Helpers;

/// <summary>
/// How a player came to a server without connecting anew
/// </summary>
/// <param name="From">what the server they were on is called</param>
/// <param name="PreviousClient">the same player on that server, or null if it was not monitored</param>
public sealed record ClientMove(string From, EFClient PreviousClient);
