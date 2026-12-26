using MofuCore.Account;

using Xunit;

namespace MofuCore.Tests;

/// <summary>MicrosoftAccount 过期判定边界：缺失 ExpiresAt 的旧账号不得因 MinValue.AddMinutes 溢出。</summary>
public sealed class MicrosoftAccountExpiryTests
{
    [Fact]
    public void Account_without_expiry_timestamp_is_treated_as_expired_instead_of_throwing()
    {
        MicrosoftAccount account = new() { Username = "legacy", AccessToken = "token", RefreshToken = "refresh" };
        Assert.Equal(default, account.ExpiresAt);
        Assert.True(account.IsExpired);
    }

    [Fact]
    public void Account_with_future_expiry_is_not_expired()
    {
        MicrosoftAccount account = new() { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        Assert.False(account.IsExpired);
    }

    [Fact]
    public void Account_within_five_minute_skew_window_is_expired()
    {
        MicrosoftAccount account = new() { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) };
        Assert.True(account.IsExpired);
    }

    [Fact]
    public void Account_with_past_expiry_is_expired()
    {
        MicrosoftAccount account = new() { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Assert.True(account.IsExpired);
    }
}
