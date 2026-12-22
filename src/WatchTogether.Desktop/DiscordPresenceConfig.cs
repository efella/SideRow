namespace WatchTogether.Desktop;

internal static class DiscordPresenceConfig
{
    public const string DefaultApplicationId = "1584933238798024748";
    public const string EnvOverrideName = "WATCHTOGETHER_DISCORD_APP_ID";

    public static string? ResolveApplicationId(Func<string, string?>? getEnv = null)
    {
        var value = (getEnv ?? Environment.GetEnvironmentVariable)(EnvOverrideName);
        if (value is null)
            return DefaultApplicationId;

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
