using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Json;
using Google.Apis.Util.Store;
using KldSync.Core.Security;

namespace KldSync.Core.Google;

/// <summary>Google token store: one DPAPI(LocalMachine)-protected JSON file in %ProgramData%\KldCalendarSync.</summary>
public sealed class DpapiDataStore : IDataStore
{
    private readonly string _path;
    private readonly object _lock = new();

    public DpapiDataStore(string path) => _path = path;

    private Dictionary<string, string> Read()
    {
        var json = SecretStore.ReadFile(_path);
        if (json is null) return new();
        return NewtonsoftJsonSerializer.Instance.Deserialize<Dictionary<string, string>>(json) ?? new();
    }

    private void Write(Dictionary<string, string> d) => SecretStore.WriteFile(_path, NewtonsoftJsonSerializer.Instance.Serialize(d));

    private static string K<T>(string key) => typeof(T).FullName + "-" + key;

    public Task StoreAsync<T>(string key, T value)
    {
        lock (_lock)
        {
            var d = Read();
            d[K<T>(key)] = NewtonsoftJsonSerializer.Instance.Serialize(value);
            Write(d);
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        lock (_lock)
        {
            var d = Read();
            if (d.Remove(K<T>(key))) Write(d);
        }
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        lock (_lock)
        {
            var d = Read();
            return Task.FromResult(d.TryGetValue(K<T>(key), out var v) ? NewtonsoftJsonSerializer.Instance.Deserialize<T>(v) : default!);
        }
    }

    public Task ClearAsync()
    {
        lock (_lock) { if (File.Exists(_path)) File.Delete(_path); }
        return Task.CompletedTask;
    }
}

public static class GoogleAuth
{
    public const string UserKey = "kld-user";

    public static GoogleAuthorizationCodeFlow CreateFlow()
    {
        if (!File.Exists(AppPaths.GoogleClientFile))
            throw new FileNotFoundException("Google OAuth client file is missing", AppPaths.GoogleClientFile);
        using var stream = File.OpenRead(AppPaths.GoogleClientFile);
        var secrets = GoogleClientSecrets.FromStream(stream).Secrets;
        return new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = secrets,
            Scopes = new[] { CalendarService.Scope.Calendar },
            DataStore = new DpapiDataStore(AppPaths.GoogleTokenFile),
            Prompt = "consent", // always return a refresh token; access_type=offline is the flow's default
        });
    }

    /// <summary>Installed-app flow with a loopback redirect (http://127.0.0.1:&lt;random port&gt;). Run by the tray.</summary>
    public static async Task<UserCredential> AuthorizeInteractiveAsync(CancellationToken ct)
    {
        var flow = CreateFlow();
        await flow.DataStore.DeleteAsync<TokenResponse>(UserKey);
        var app = new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver());
        return await app.AuthorizeAsync(UserKey, ct);
    }

    /// <summary>Loads the stored credential (service side). Null when Google is not authorized yet.</summary>
    public static async Task<UserCredential?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(AppPaths.GoogleClientFile) || !File.Exists(AppPaths.GoogleTokenFile)) return null;
        var flow = CreateFlow();
        var token = await flow.LoadTokenAsync(UserKey, ct);
        if (token?.RefreshToken is null) return null;
        return new UserCredential(flow, UserKey, token);
    }

    public static bool IsInvalidGrant(Exception ex) =>
        ex is TokenResponseException tre && string.Equals(tre.Error?.Error, "invalid_grant", StringComparison.OrdinalIgnoreCase)
        || ex.InnerException is not null && IsInvalidGrant(ex.InnerException);
}
