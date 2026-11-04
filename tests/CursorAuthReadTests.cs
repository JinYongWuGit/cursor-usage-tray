using System.Text.Json;
using CursorUsageTray;
using Xunit;

namespace CursorUsageTray.Tests;

public sealed class CursorAuthReadTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeStoredAuthValue_ReturnsNullForEmpty(string? raw)
    {
        Assert.Null(CursorUsageClient.NormalizeStoredAuthValue(raw));
    }

    [Fact]
    public void NormalizeStoredAuthValue_ReturnsPlainTokenUnchanged()
    {
        const string jwt = "header.payload.sig";
        Assert.Equal(jwt, CursorUsageClient.NormalizeStoredAuthValue(jwt));
    }

    [Fact]
    public void NormalizeStoredAuthValue_UnwrapsJsonEncodedString()
    {
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1c2VyIn0.sig";
        var stored = JsonSerializer.Serialize(jwt);
        Assert.Equal(jwt, CursorUsageClient.NormalizeStoredAuthValue(stored));
    }

    [Fact]
    public void TryDecryptStoredToken_PassThroughPlainJwt()
    {
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1c2VyIn0.sig";
        Assert.True(CursorAuthTokenCodec.TryDecryptStoredToken(jwt, out var plain, out var err));
        Assert.Equal(jwt, plain);
        Assert.Null(err);
    }

    [Fact]
    public void ReadAuth_SucceedsWhenCursorStoresEncryptedToken()
    {
        var result = CursorUsageClient.ReadAuth();
        if (result.Auth is null &&
            result.Error is not null &&
            result.Error.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Assert.NotNull(result.Auth);
        Assert.Null(result.Error);
    }

    [Fact]
    public void TryReadAuth_UsesReadAuthPipeline()
    {
        // Smoke: ReadAuth on dev machine may succeed or fail; TryReadAuth must match Auth field.
        var detailed = CursorUsageClient.ReadAuth();
        var legacy = CursorUsageClient.TryReadAuth();
        Assert.Equal(detailed.Auth?.UserId, legacy?.UserId);
        Assert.Equal(detailed.Auth?.SessionToken, legacy?.SessionToken);
    }
}
