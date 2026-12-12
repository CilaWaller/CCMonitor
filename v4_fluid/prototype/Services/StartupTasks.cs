namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Composition-layer startup work. These tasks need the core to be up, but they
/// belong to features (vault, router), not to the core wrapper itself — keeping
/// them here is what lets <c>Services.Core</c> stay free of Router/Providers
/// references. They run after the first frame so the window shows immediately.
/// </summary>
public static class StartupTasks
{
    public static void RunPostLaunchMigrations()
    {
        MigrateVaultPlaintext();
        MigrateRouterCredentials();
    }

    /// <summary>
    /// Opening the vault triggers the one-time enc: -> plaintext migration in
    /// core, so it has to happen before the vault page is first used.
    /// </summary>
    private static void MigrateVaultPlaintext()
    {
        try
        {
            var (ok, error) = AppServices.Vault.Open();
            if (!ok)
                Program.Log($"StartupTasks.VaultMigrate skipped: {error}");
        }
        catch (Exception ex)
        {
            Program.Log("StartupTasks.VaultMigrate", ex);
        }
    }

    /// <summary>
    /// Router passwords used to live in Windows Credential Manager; the plaintext
    /// sidecar next to routers.json is what portable exports carry.
    /// </summary>
    private static void MigrateRouterCredentials()
    {
        try
        {
            var profiles = Router.RouterProfileStore.Load();
            Router.RouterCredentials.MigrateAll(profiles);
        }
        catch (Exception ex)
        {
            Program.Log("StartupTasks.RouterCredentialMigrate", ex);
        }
    }
}
