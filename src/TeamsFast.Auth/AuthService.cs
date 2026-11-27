using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using MsalLogLevel = Microsoft.Identity.Client.LogLevel;

namespace TeamsFast.Auth;

/// <summary>
/// Microsoft Entra ID authentication (public client, Authorization Code + PKCE via MSAL.NET).
/// Interactive sign-in uses the system browser with a loopback redirect, or WAM when configured.
/// The token cache is persisted with DPAPI (CurrentUser) by MSAL's cache helper; tokens never touch plaintext storage.
/// </summary>
public sealed class AuthService : IAccessTokenProvider, IDisposable
{
    private readonly AppConfig _config;
    private readonly ILogger<AuthService> _logger;
    private readonly string _cacheDirectory;
    private readonly Func<IntPtr> _parentWindow;
    private readonly SemaphoreSlim _interactiveGate = new(1, 1);
    private IPublicClientApplication? _pca;
    private MsalCacheHelper? _cacheHelper;
    private IAccount? _account;

    public AuthService(AppConfig config, string cacheDirectory, Func<IntPtr> parentWindow, ILogger<AuthService> logger)
    {
        _config = config;
        _cacheDirectory = cacheDirectory;
        _parentWindow = parentWindow;
        _logger = logger;
    }

    public event EventHandler<AccountInfo?>? AccountChanged;

    public AccountInfo? CurrentAccount { get; private set; }

    private string[] Scopes => [.. _config.Scopes];

    public async Task InitializeAsync()
    {
        if (_pca is not null)
        {
            return;
        }

        // "cp1" declares Continuous Access Evaluation support: Graph may return claims challenges.
        var builder = PublicClientApplicationBuilder
            .Create(_config.ClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, _config.TenantId)
            .WithClientName("TeamsFast")
            .WithClientVersion(typeof(AuthService).Assembly.GetName().Version?.ToString() ?? "0.1")
            .WithClientCapabilities(["cp1"])
            .WithLogging(MsalLog, MsalLogLevel.Error, enablePiiLogging: false, enableDefaultPlatformLogging: false);

        if (_config.UseBroker)
        {
            builder = builder
                .WithParentActivityOrWindow(_parentWindow)
                .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows) { Title = "TeamsFast" });
        }
        else
        {
            builder = builder.WithRedirectUri(_config.RedirectUri);
        }

        _pca = builder.Build();

        Directory.CreateDirectory(_cacheDirectory);
        var storage = new StorageCreationPropertiesBuilder("msal_token_cache.bin", _cacheDirectory).Build();
        _cacheHelper = await MsalCacheHelper.CreateAsync(storage).ConfigureAwait(false);
        _cacheHelper.VerifyPersistence();
        _cacheHelper.RegisterCache(_pca.UserTokenCache);
    }

    /// <summary>Accounts with tokens in the local cache (for account switching).</summary>
    public async Task<IReadOnlyList<AccountInfo>> GetCachedAccountsAsync()
    {
        var pca = Pca;
        var accounts = await pca.GetAccountsAsync().ConfigureAwait(false);
        return accounts.Select(ToInfo).ToList();
    }

    /// <summary>Restores a session silently. Returns null when interactive sign-in is required.</summary>
    public async Task<AccountInfo?> TryRestoreAsync(string? preferredHomeAccountId, CancellationToken ct)
    {
        var pca = Pca;
        var accounts = (await pca.GetAccountsAsync().ConfigureAwait(false)).ToList();
        var account = accounts.FirstOrDefault(a => a.HomeAccountId?.Identifier == preferredHomeAccountId)
            ?? accounts.FirstOrDefault(a => string.Equals(a.HomeAccountId?.TenantId, _config.TenantId, StringComparison.OrdinalIgnoreCase))
            ?? accounts.FirstOrDefault();

        if (account is null && _config.UseBroker)
        {
            account = PublicClientApplication.OperatingSystemAccount;
        }

        if (account is null)
        {
            return null;
        }

        try
        {
            var result = await pca.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct).ConfigureAwait(false);
            SetAccount(result.Account);
            return CurrentAccount;
        }
        catch (MsalUiRequiredException ex)
        {
            _logger.LogInformation("Silent session restore requires interaction ({Classification})", ex.Classification);
            return null;
        }
    }

    /// <summary>Interactive sign-in through the system browser (or WAM). Supports MFA, Conditional Access and claims challenges.</summary>
    public async Task<AccountInfo> SignInInteractiveAsync(string? claims, bool selectAccount, CancellationToken ct)
    {
        var pca = Pca;
        await _interactiveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var request = pca.AcquireTokenInteractive(Scopes)
                .WithUseEmbeddedWebView(false)
                .WithSystemWebViewOptions(new SystemWebViewOptions
                {
                    HtmlMessageSuccess = "<html><body style='font-family:Segoe UI;padding:2em'><h3>Signed in to TeamsFast</h3><p>You can close this tab and return to the app.</p></body></html>",
                    HtmlMessageError = "<html><body style='font-family:Segoe UI;padding:2em'><h3>Sign-in failed</h3><p>Error: {0}</p><p>{1}</p></body></html>",
                });

            if (!string.IsNullOrEmpty(claims))
            {
                request = request.WithClaims(claims);
            }

            if (_account is not null && !selectAccount)
            {
                request = request.WithAccount(_account);
            }
            else
            {
                request = request.WithPrompt(Prompt.SelectAccount);
            }

            if (_config.UseBroker)
            {
                request = request.WithParentActivityOrWindow(_parentWindow());
            }

            var result = await request.ExecuteAsync(ct).ConfigureAwait(false);
            SetAccount(result.Account);
            return CurrentAccount!;
        }
        finally
        {
            _interactiveGate.Release();
        }
    }

    /// <summary>Silent token acquisition with automatic refresh. Throws <see cref="AuthenticationRequiredException"/> when the user must interact.</summary>
    public async Task<string> GetAccessTokenAsync(string? claims, bool forceRefresh, CancellationToken cancellationToken)
    {
        var pca = Pca;
        var account = _account ?? throw new AuthenticationRequiredException("Not signed in.");
        try
        {
            var request = pca.AcquireTokenSilent(Scopes, account).WithForceRefresh(forceRefresh);
            if (!string.IsNullOrEmpty(claims))
            {
                request = request.WithClaims(claims);
            }

            var result = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return result.AccessToken;
        }
        catch (MsalUiRequiredException ex)
        {
            _logger.LogWarning("Token refresh requires interaction ({Classification}, {Code})", ex.Classification, ex.ErrorCode);
            throw new AuthenticationRequiredException("Your session needs to be renewed. Please sign in again.", claims ?? ex.Claims, ex);
        }
        catch (MsalServiceException ex) when (ex.ErrorCode is "invalid_grant")
        {
            _logger.LogWarning("Refresh token rejected ({Code})", ex.ErrorCode);
            throw new AuthenticationRequiredException("Your session was revoked or expired. Please sign in again.", claims, ex);
        }
    }

    /// <summary>Switches to another cached account (silently, or returns null if interaction needed).</summary>
    public async Task<AccountInfo?> SwitchAccountAsync(string homeAccountId, CancellationToken ct)
    {
        var accounts = await Pca.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault(a => a.HomeAccountId?.Identifier == homeAccountId);
        if (account is null)
        {
            return null;
        }

        try
        {
            var result = await Pca.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct).ConfigureAwait(false);
            SetAccount(result.Account);
            return CurrentAccount;
        }
        catch (MsalUiRequiredException)
        {
            _account = account;
            return null;
        }
    }

    /// <summary>Removes the account's tokens from the cache. Caller is responsible for wiping account data.</summary>
    public async Task SignOutAsync(string? homeAccountId)
    {
        var accounts = await Pca.GetAccountsAsync().ConfigureAwait(false);
        foreach (var a in accounts.Where(a => homeAccountId is null || a.HomeAccountId?.Identifier == homeAccountId))
        {
            await Pca.RemoveAsync(a).ConfigureAwait(false);
        }

        if (homeAccountId is null || _account?.HomeAccountId?.Identifier == homeAccountId)
        {
            _account = null;
            CurrentAccount = null;
            AccountChanged?.Invoke(this, null);
        }
    }

    public void Dispose()
    {
        _interactiveGate.Dispose();
    }

    private IPublicClientApplication Pca => _pca ?? throw new InvalidOperationException("AuthService.InitializeAsync must be called first.");

    private void SetAccount(IAccount account)
    {
        _account = account;
        CurrentAccount = ToInfo(account);
        AccountChanged?.Invoke(this, CurrentAccount);
    }

    private static AccountInfo ToInfo(IAccount a)
    {
        var home = a.HomeAccountId?.Identifier ?? a.Username;
        return new AccountInfo(
            home,
            a.HomeAccountId?.TenantId ?? string.Empty,
            a.HomeAccountId?.ObjectId ?? string.Empty,
            a.Username,
            null);
    }

    private void MsalLog(MsalLogLevel level, string message, bool containsPii)
    {
        if (containsPii)
        {
            return;
        }

        // MSAL can deliver Info/Verbose lines even when the configured level is Error (cache-partition and
        // token-metrics chatter), so filter on the real level here: errors only, never PII or tokens.
        if (level != MsalLogLevel.Error)
        {
            return;
        }

        _logger.LogError("MSAL: {Message}", message);
    }
}
