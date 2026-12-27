#nullable enable
namespace SharedLibraryCore.Helpers;

/// <summary>What came of a request to a network</summary>
/// <param name="Success">if it was done</param>
/// <param name="Reason">why not, in the network's own words. Empty if it did not say</param>
public sealed record ServerNetworkResult(bool Success, string Reason = "");
