using System;
using Huginn.Models;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Huginn.Services;

/// <summary>
/// Resolves the correct platform-specific service implementations at runtime.
/// Uses Activator.CreateInstance with type names to avoid compile-time references
/// to platform-specific types that may not be present in the build.
/// </summary>
public static class PlatformFactory
{
#if WINDOWS
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.TaskbarBadgeService", "Huginn")]
#else
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.DockBadgeService", "Huginn")]
#endif
    public static IBadgeService CreateBadgeService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Create<IBadgeService>("Huginn.Services.TaskbarBadgeService");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return Create<IBadgeService>("Huginn.Services.DockBadgeService");
        return new NullBadgeService();
    }

#if WINDOWS
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.WinToastService", "Huginn")]
#else
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.MacNotificationService", "Huginn")]
#endif
    public static INotificationService CreateNotificationService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Create<INotificationService>("Huginn.Services.WinToastService");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return Create<INotificationService>("Huginn.Services.MacNotificationService");
        return new NullNotificationService();
    }

#if WINDOWS
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.WinCredentialStore", "Huginn")]
#else
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.KeychainCredentialStore", "Huginn")]
#endif
    public static ICredentialStore CreateCredentialStore()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Create<ICredentialStore>("Huginn.Services.WinCredentialStore");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return new SecretVault(
                Create<ICredentialStore>("Huginn.Services.KeychainCredentialStore"),
                // Fixed rather than per profile, since every profile shares the one entry.
                System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Huginn", "vault.lock"));
        return new FileCredentialStore();
    }

    /// <summary>The one store this process keeps its secrets in, made on first use.</summary>
    public static ICredentialStore CredentialStore => _credentialStore.Value;

    private static readonly Lazy<ICredentialStore> _credentialStore = new(CreateCredentialStore);

    /// <summary>
    /// Where an Azure sign-in keeps its tokens. On macOS that is the same keychain entry as
    /// everything else, so an update brings one question rather than one more per sign-in. Elsewhere
    /// the library's own encrypted file, which asks nothing.
    /// </summary>
    public static Azure.Identity.TokenCachePersistenceOptions TokenCacheOptions(string name) =>
        CredentialStore is SecretVault vault
            ? new VaultTokenCacheOptions(vault, name)
            : new Azure.Identity.TokenCachePersistenceOptions { Name = name };

#if WINDOWS
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.WinAutoStartService", "Huginn")]
#else
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, "Huginn.Services.MacAutoStartService", "Huginn")]
#endif
    public static IAutoStartService CreateAutoStartService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Create<IAutoStartService>("Huginn.Services.WinAutoStartService");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return Create<IAutoStartService>("Huginn.Services.MacAutoStartService");
        return new NullAutoStartService();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2057",
        Justification = "Each caller's [DynamicDependency] attributes preserve the exact types this lookup resolves; the trimmer just can't see the connection through a Type.GetType(string) call.")]
    private static T Create<T>(string typeName)
    {
        var type = Type.GetType(typeName)
                   ?? throw new PlatformNotSupportedException($"Could not find type {typeName}");
        return (T)Activator.CreateInstance(type)!;
    }

    // Fallback no-op implementations for unsupported platforms
    private sealed class NullBadgeService : IBadgeService
    {
        public bool Initialize(IntPtr nativeHandle) => false;
        public void SetBadge(int count, HealthLevel level = HealthLevel.Green) { }
        public void Dispose() { }
    }

    private sealed class NullNotificationService : INotificationService
    {
        public void RegisterActivation() { }
        public void ShowNewPullRequest(string title, string author, string repo, string url) { }
        public void ShowBuildFailed(string pipelineName, string branch, string url) { }
        public void ShowSentryIssue(string title, string project, string impact, string url, bool isRegression) { }
        public void ShowServiceFinding(string subject, string resource, string detail) { }
        public void ShowSummary(string heading, string subject, string detail, string url) { }
    }

    private sealed class FileCredentialStore : ICredentialStore
    {
        private static readonly bool _warned;

        static FileCredentialStore()
        {
            _warned = false;
        }

        private static string FilePath(string name) =>
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Huginn", $".cred_{name}");

        public string? Get(string targetName)
        {
            WarnOnce();
            var path = FilePath(targetName);
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
        }

        public bool Set(string targetName, string secret, string? userName = null)
        {
            WarnOnce();
            try
            {
                var path = FilePath(targetName);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, secret);
                return true;
            }
            catch { return false; }
        }

        public bool Delete(string targetName)
        {
            try { System.IO.File.Delete(FilePath(targetName)); return true; }
            catch { return false; }
        }

        private static void WarnOnce()
        {
            if (!_warned)
                Log.Warn("Using plaintext FileCredentialStore fallback: credentials are NOT encrypted. Use Windows or macOS for secure storage.");
        }
    }

    private sealed class NullAutoStartService : IAutoStartService
    {
        public bool IsEnabled => false;
        public void Enable(string executablePath) { }
        public void Disable() { }
    }
}
