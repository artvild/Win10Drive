using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Foundation;
using Windows.Security.Authentication.Web;
using Windows.Security.Credentials;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Win10Drive
{
    public class AuthException : Exception
    {
        public string Code { get; private set; }

        public AuthException(string code, string message) : base(message)
        {
            Code = code;
        }
    }

    public class SignInResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public string Error { get; set; }
    }

    // Tema de la app: claro, oscuro o el del sistema
    public static class ThemeManager
    {
        public static Windows.UI.Xaml.ElementTheme Element
        {
            get
            {
                switch (AppSettings.Theme)
                {
                    case "light": return Windows.UI.Xaml.ElementTheme.Light;
                    case "dark": return Windows.UI.Xaml.ElementTheme.Dark;
                    default: return Windows.UI.Xaml.ElementTheme.Default;
                }
            }
        }

        // Al arrancar la app (solo se puede en el constructor de App): menús y ventanas emergentes usan este tema
        public static void ApplyToApplication(Windows.UI.Xaml.Application app)
        {
            try
            {
                if (AppSettings.Theme == "light") app.RequestedTheme = Windows.UI.Xaml.ApplicationTheme.Light;
                else if (AppSettings.Theme == "dark") app.RequestedTheme = Windows.UI.Xaml.ApplicationTheme.Dark;
            }
            catch (Exception) { }
        }

        // En cualquier momento: cambia las pantallas al instante
        public static void ApplyToWindow()
        {
            try
            {
                var root = Windows.UI.Xaml.Window.Current.Content as Windows.UI.Xaml.FrameworkElement;
                if (root != null) root.RequestedTheme = Element;
                var shell = root as AppShell;
                if (shell != null) shell.Frame.RequestedTheme = Element;
            }
            catch (Exception) { }
        }
    }

    // Opciones guardadas de la app (se conservan al cerrarla)
    public static class AppSettings
    {
        private static object Get(string key)
        {
            return ApplicationData.Current.LocalSettings.Values[key];
        }

        private static void Set(string key, object value)
        {
            ApplicationData.Current.LocalSettings.Values[key] = value;
        }

        // "Name", "DateDesc", "DateAsc", "SizeDesc" o "SizeAsc"
        public static string SortMode
        {
            get { return (Get("SortMode") as string) ?? "Name"; }
            set { Set("SortMode", value); }
        }

        // Espacio máximo (en MB) para miniaturas y listas guardadas en el teléfono: unas 3.500 fotos y videos ocupan unos 35 MB
        public static int CacheLimitMb
        {
            get { return 150; }
        }

        // Pruebas internas visibles en Configuración (se activan tocando 5 veces "Win10Drive" en Acerca de)
        public static bool DevTools
        {
            get { return Get("DevTools") is bool && (bool)Get("DevTools"); }
            set { Set("DevTools", value); }
        }

        // true = miniaturas, false = lista
        public static bool GridMode
        {
            get
            {
                object value = Get("GridMode");
                return value is bool ? (bool)value : false;
            }
            set { Set("GridMode", value); }
        }

        // "system" (por defecto), "light" o "dark"
        public static string Theme
        {
            get
            {
                string value = Get("Theme") as string;
                return value == "light" || value == "dark" ? value : "system";
            }
            set { Set("Theme", value); }
        }

        public static string UserName
        {
            get { return Get("UserName") as string; }
            set
            {
                if (value == null) ApplicationData.Current.LocalSettings.Values.Remove("UserName");
                else Set("UserName", value);
            }
        }
    }

    // Ayudas para leer JSON sin que falle si falta un campo
    internal static class GraphJson
    {
        public static string Str(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.String) return v.GetString();
            return null;
        }

        public static double Num(JsonObject o, string key, double fallback)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.Number) return v.GetNumber();
            return fallback;
        }

        public static JsonObject Obj(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.Object) return v.GetObject();
            return null;
        }

        public static JsonArray Arr(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.Array) return v.GetArray();
            return null;
        }
    }

    // Inicio de sesión con cuenta Microsoft (PKCE: no se guarda ningún secreto en la app)
    public static class OneDriveAuth
    {
        // ID de aplicación propio de Win10Drive (registrado en Azure). Se define en Secrets.cs, que no se sube al repositorio
        public const string ClientId = Secrets.OneDriveClientId;

        private const string Authority = "https://login.microsoftonline.com/common/oauth2/v2.0/";
        private const string RedirectUri = "https://login.microsoftonline.com/common/oauth2/nativeclient";
        private const string Scopes = "Files.ReadWrite User.Read offline_access";
        private const string VaultResource = "Win10Drive.OneDrive";

        private static readonly HttpClient Http = new HttpClient();
        private static readonly SemaphoreSlim RefreshLock = new SemaphoreSlim(1, 1);

        private static bool? _signedIn;
        private static string _accessToken;
        private static DateTime _expiresUtc = DateTime.MinValue;

        public static bool IsSignedIn
        {
            get
            {
                // Se consulta la bóveda una sola vez (es lenta y esta propiedad se pregunta muchas veces)
                if (_signedIn == null) _signedIn = GetRefreshToken() != null;
                return _signedIn.Value;
            }
        }

        public static string UserName
        {
            get { return AppSettings.UserName; }
        }

        public static async Task<SignInResult> SignInAsync()
        {
            var outcome = new SignInResult();
            try
            {
                string verifier = NewVerifier();
                string challenge = ChallengeFor(verifier);

                var startUri = new Uri(Authority + "authorize" +
                    "?client_id=" + Uri.EscapeDataString(ClientId) +
                    "&response_type=code" +
                    "&redirect_uri=" + Uri.EscapeDataString(RedirectUri) +
                    "&response_mode=query" +
                    "&scope=" + Uri.EscapeDataString(Scopes) +
                    "&code_challenge=" + challenge +
                    "&code_challenge_method=S256" +
                    "&prompt=select_account");

                WebAuthenticationResult result = await WebAuthenticationBroker.AuthenticateAsync(
                    WebAuthenticationOptions.None, startUri, new Uri(RedirectUri));

                if (result.ResponseStatus == WebAuthenticationStatus.UserCancel)
                {
                    outcome.Cancelled = true;
                    return outcome;
                }
                if (result.ResponseStatus == WebAuthenticationStatus.ErrorHttp)
                {
                    outcome.Error = Loc.F("No se pudo conectar con Microsoft (error {0}).", result.ResponseErrorDetail);
                    return outcome;
                }

                var query = new WwwFormUrlDecoder(new Uri(result.ResponseData).Query);
                string code = Param(query, "code");
                if (code == null)
                {
                    outcome.Error = Param(query, "error_description") ?? Loc.T("Microsoft no devolvió la autorización.");
                    return outcome;
                }

                var form = new Dictionary<string, string>
                {
                    { "client_id", ClientId },
                    { "scope", Scopes },
                    { "code", code },
                    { "redirect_uri", RedirectUri },
                    { "grant_type", "authorization_code" },
                    { "code_verifier", verifier }
                };
                JsonObject json = await PostTokenAsync(form);
                StoreTokens(json);

                // Nombre de la cuenta, solo para mostrarlo en el menú
                try
                {
                    JsonObject me = await Graph.GetJsonAsync("https://graph.microsoft.com/v1.0/me?$select=displayName,userPrincipalName");
                    AppSettings.UserName = GraphJson.Str(me, "displayName") ?? GraphJson.Str(me, "userPrincipalName");
                }
                catch (Exception) { }

                outcome.Success = true;
            }
            catch (Exception ex)
            {
                outcome.Error = ex.Message;
            }
            return outcome;
        }

        public static void SignOut()
        {
            ClearRefreshToken();
            _accessToken = null;
            _expiresUtc = DateTime.MinValue;
            AppSettings.UserName = null;
        }

        // Devuelve un token válido (renovándolo si hace falta) o null si no hay sesión
        public static async Task<string> GetAccessTokenAsync()
        {
            if (_accessToken != null && DateTime.UtcNow < _expiresUtc.AddMinutes(-2)) return _accessToken;

            await RefreshLock.WaitAsync();
            try
            {
                if (_accessToken != null && DateTime.UtcNow < _expiresUtc.AddMinutes(-2)) return _accessToken;

                // Si el token guardado la vez anterior sigue vigente (dura ~1 hora) se usa directamente: se ahorra más de 1 segundo
                if (LoadSavedAccessToken())
                {
                    Perf.Mark("Sesión: token guardado reutilizado");
                    return _accessToken;
                }

                string refresh = GetRefreshToken();
                if (refresh == null) return null;

                long renewStarted = Perf.Now;
                try
                {
                    var form = new Dictionary<string, string>
                    {
                        { "client_id", ClientId },
                        { "scope", Scopes },
                        { "refresh_token", refresh },
                        { "grant_type", "refresh_token" }
                    };
                    StoreTokens(await PostTokenAsync(form));
                    Perf.Mark("Sesión: token renovado", renewStarted);
                    return _accessToken;
                }
                catch (AuthException ex)
                {
                    // Sesión caducada o revocada: se cierra para que el usuario inicie de nuevo
                    if (ex.Code == "invalid_grant")
                    {
                        SignOut();
                    }
                    return null;
                }
                catch (Exception)
                {
                    // Sin conexión: se conserva la sesión
                    return null;
                }
            }
            finally
            {
                RefreshLock.Release();
            }
        }

        private static async Task<JsonObject> PostTokenAsync(Dictionary<string, string> form)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (HttpResponseMessage response = await Http.PostAsync(Authority + "token", content))
            {
                string text = await response.Content.ReadAsStringAsync();

                JsonObject json;
                if (!JsonObject.TryParse(text, out json))
                {
                    throw new AuthException("server", Loc.T("Respuesta no válida del servidor de Microsoft."));
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw new AuthException(
                        GraphJson.Str(json, "error") ?? "error",
                        GraphJson.Str(json, "error_description") ?? Loc.T("No se pudo iniciar sesión."));
                }
                return json;
            }
        }

        private static void StoreTokens(JsonObject json)
        {
            _accessToken = GraphJson.Str(json, "access_token");
            _expiresUtc = DateTime.UtcNow.AddSeconds(GraphJson.Num(json, "expires_in", 3600));

            string refresh = GraphJson.Str(json, "refresh_token");
            if (!string.IsNullOrEmpty(refresh))
            {
                SaveRefreshToken(refresh);
            }
            SaveCredential("access", _expiresUtc.Ticks.ToString() + "|" + _accessToken);
        }

        private static bool LoadSavedAccessToken()
        {
            try
            {
                string value = ReadCredential("access");
                if (value == null) return false;
                int bar = value.IndexOf('|');
                if (bar < 1) return false;

                long ticks;
                if (!long.TryParse(value.Substring(0, bar), out ticks)) return false;
                var expires = new DateTime(ticks, DateTimeKind.Utc);
                if (DateTime.UtcNow >= expires.AddMinutes(-5)) return false;

                _accessToken = value.Substring(bar + 1);
                _expiresUtc = expires;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string ReadCredential(string user)
        {
            try
            {
                var vault = new PasswordVault();
                PasswordCredential credential = vault.FindAllByResource(VaultResource).FirstOrDefault(c => c.UserName == user);
                if (credential == null) return null;
                credential.RetrievePassword();
                return credential.Password;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SaveCredential(string user, string value)
        {
            try
            {
                var vault = new PasswordVault();
                try
                {
                    foreach (PasswordCredential old in vault.FindAllByResource(VaultResource).Where(c => c.UserName == user).ToList())
                    {
                        vault.Remove(old);
                    }
                }
                catch (Exception) { }
                vault.Add(new PasswordCredential(VaultResource, user, value));
            }
            catch (Exception) { }
        }

        // El token de renovación se guarda en la bóveda segura de Windows (PasswordVault)
        private static string GetRefreshToken()
        {
            return ReadCredential("refresh");
        }

        private static void SaveRefreshToken(string token)
        {
            SaveCredential("refresh", token);
            _signedIn = true;
        }

        private static void ClearRefreshToken()
        {
            _signedIn = false;
            try
            {
                var vault = new PasswordVault();
                foreach (PasswordCredential credential in vault.FindAllByResource(VaultResource).ToList())
                {
                    vault.Remove(credential);
                }
            }
            catch (Exception) { }
        }

        private static string Param(WwwFormUrlDecoder query, string name)
        {
            try { return query.GetFirstValueByName(name); }
            catch (Exception) { return null; }
        }

        private static string Base64Url(IBuffer buffer)
        {
            return CryptographicBuffer.EncodeToBase64String(buffer).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string NewVerifier()
        {
            return Base64Url(CryptographicBuffer.GenerateRandom(48));
        }

        private static string ChallengeFor(string verifier)
        {
            IBuffer data = CryptographicBuffer.ConvertStringToBinary(verifier, BinaryStringEncoding.Utf8);
            HashAlgorithmProvider sha = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
            return Base64Url(sha.HashData(data));
        }
    }
}
