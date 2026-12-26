using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace WH3AssetHost;

/// <summary>
/// The private file `serve --connect` reads: {"port":1234,"token":"64 hex characters"}.
/// The token is a secret, so no error message may repeat the file's contents.
/// </summary>
public sealed record AssetHostConnectInfo(int Port, string Token)
{
    private const int MaxFileBytes = 4096;
    private const int TokenLength = 64;
    private const string BadContent =
        "The connect file must hold {\"port\":<1-65535>,\"token\":\"<64 hex characters>\"}.";

    public static bool TryLoad(
        string path,
        [NotNullWhen(true)] out AssetHostConnectInfo? info,
        [NotNullWhen(false)] out string? error)
    {
        info = null;
        byte[] bytes;
        try
        {
            using var file = File.OpenRead(path);
            var buffer = new byte[MaxFileBytes + 1];
            var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > MaxFileBytes)
            {
                error = "The connect file is too large.";
                return false;
            }
            bytes = buffer[..length];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            error = $"The connect file could not be read: {exception.Message}";
            return false;
        }

        error = BadContent;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            int? port = null;
            string? token = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("port")
                    && port == null
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out var number))
                {
                    port = number;
                }
                else if (property.NameEquals("token")
                    && token == null
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    token = property.Value.GetString();
                }
                else
                {
                    return false;
                }
            }

            if (port is not (> 0 and <= ushort.MaxValue)
                || token is not { Length: TokenLength }
                || !token.All(char.IsAsciiHexDigit))
            {
                return false;
            }

            info = new AssetHostConnectInfo(port.Value, token);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            error = BadContent;
            return false;
        }
    }

    // The record's generated ToString would print the token.
    public override string ToString() => $"AssetHostConnectInfo {{ Port = {Port} }}";
}
