using System.Net.Http.Headers;

namespace AeroFlow.Agent.Audio;

/// <summary>
/// The download contract of core: GET internal/v1/audio-assets/{id}/file with the
/// agent token as a bearer token (task 038).
/// </summary>
public static class CoreDownload
{
    public static string FilePath(Guid audioAssetId) => $"internal/v1/audio-assets/{audioAssetId}/file";

    public static AuthenticationHeaderValue Authorization(string token) => new("Bearer", token);
}
