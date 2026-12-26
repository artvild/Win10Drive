using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Security.Cryptography;
using Windows.Security.Credentials.UI;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Win10Drive
{
    // Bloqueo con PIN de 4 a 6 dígitos (la longitud elegida se guarda para saber cuándo comprobarlo). El PIN nunca se guarda tal cual: solo una huella (hash) con una sal al azar.
    public static class PinLock
    {
        public const int MinLength = 4;
        public const int MaxLength = 6;

        // Longitud del PIN guardado (los PIN anteriores, sin dato guardado, son de 4)
        public static int Length
        {
            get
            {
                object value = ApplicationData.Current.LocalSettings.Values["PinLength"];
                int length = value is int ? (int)value : MinLength;
                return (length >= MinLength && length <= MaxLength) ? length : MinLength;
            }
        }

        public static bool BiometricEnabled
        {
            get
            {
                object value = ApplicationData.Current.LocalSettings.Values["PinBiometric"];
                return value is bool && (bool)value;
            }
            set { ApplicationData.Current.LocalSettings.Values["PinBiometric"] = value; }
        }

        public static async Task<bool> IsBiometricAvailableAsync()
        {
            try
            {
                return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static async Task<bool> VerifyBiometricAsync(string message)
        {
            try
            {
                return await UserConsentVerifier.RequestVerificationAsync(message) == UserConsentVerificationResult.Verified;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Minutos en segundo plano antes de volver a pedir el PIN: 0 = al salir de la app, o 1, 2 o 5 minutos
        public static int LockAfterMinutes
        {
            get
            {
                object value = ApplicationData.Current.LocalSettings.Values["PinLockMinutes"];
                int minutes = value is int ? (int)value : 1;
                return (minutes == 0 || minutes == 2 || minutes == 5) ? minutes : 1;
            }
            set { ApplicationData.Current.LocalSettings.Values["PinLockMinutes"] = value; }
        }

        // Al abrir el selector de archivos, el menú de compartir u otra app, la app pasa a segundo plano a propósito:
        // al volver no se pide el PIN (solo una vez y si ocurre en los próximos 2 minutos)
        private static DateTime _externalUntilUtc = DateTime.MinValue;

        public static void ExpectExternalApp()
        {
            _externalUntilUtc = DateTime.UtcNow.AddMinutes(2);
        }

        // ¿Hay que pedir el PIN al volver a la app?
        public static bool ShouldLockAfter(DateTime suspendedUtc)
        {
            if (DateTime.UtcNow < _externalUntilUtc)
            {
                _externalUntilUtc = DateTime.MinValue;
                return false;
            }

            return (DateTime.UtcNow - suspendedUtc).TotalSeconds >= LockAfterMinutes * 60;
        }

        private const int MaxFailures = 5;
        private const int WaitAfterFailuresSeconds = 30;

        // Datos con los que se abrió la app, para continuar después de desbloquear
        public static string LaunchArguments;

        private static int _failures;
        private static DateTime _blockedUntilUtc = DateTime.MinValue;

        private static object Get(string key)
        {
            return ApplicationData.Current.LocalSettings.Values[key];
        }

        public static bool IsEnabled
        {
            get { return Get("PinHash") is string && Get("PinSalt") is string; }
        }

        private static string Hash(string salt, string pin)
        {
            HashAlgorithmProvider provider = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
            var data = CryptographicBuffer.ConvertStringToBinary(salt + ":" + pin, BinaryStringEncoding.Utf8);
            return CryptographicBuffer.EncodeToBase64String(provider.HashData(data));
        }

        public static bool IsValidFormat(string pin)
        {
            return pin != null && pin.Length == Length && pin.All(c => c >= '0' && c <= '9');
        }

        private static bool IsDigits(string pin, int min, int max)
        {
            return pin != null && pin.Length >= min && pin.Length <= max && pin.All(c => c >= '0' && c <= '9');
        }

        public static void Save(string pin)
        {
            string salt = CryptographicBuffer.EncodeToBase64String(CryptographicBuffer.GenerateRandom(16));
            ApplicationData.Current.LocalSettings.Values["PinSalt"] = salt;
            ApplicationData.Current.LocalSettings.Values["PinHash"] = Hash(salt, pin);
            ApplicationData.Current.LocalSettings.Values["PinLength"] = pin.Length;
            _failures = 0;
        }

        public static void Clear()
        {
            ApplicationData.Current.LocalSettings.Values.Remove("PinSalt");
            ApplicationData.Current.LocalSettings.Values.Remove("PinHash");
            ApplicationData.Current.LocalSettings.Values.Remove("PinLength");
            ApplicationData.Current.LocalSettings.Values.Remove("PinBiometric");
            _failures = 0;
        }

        public static int WaitSeconds
        {
            get
            {
                double left = (_blockedUntilUtc - DateTime.UtcNow).TotalSeconds;
                return left > 0 ? (int)Math.Ceiling(left) : 0;
            }
        }

        // Comprueba el PIN. Tras varios errores seguidos obliga a esperar un rato.
        public static bool Verify(string pin)
        {
            if (WaitSeconds > 0) return false;

            string salt = Get("PinSalt") as string;
            string hash = Get("PinHash") as string;
            if (salt == null || hash == null) return true;

            if (IsValidFormat(pin) && Hash(salt, pin) == hash)
            {
                _failures = 0;
                return true;
            }

            _failures++;
            if (_failures >= MaxFailures)
            {
                _failures = 0;
                _blockedUntilUtc = DateTime.UtcNow.AddSeconds(WaitAfterFailuresSeconds);
            }
            return false;
        }

        private static async Task<string> PromptAsync(string title, string message, int minLength, int maxLength)
        {
            // Se usa una caja de texto con teclado numérico (la de contraseña a veces muestra el de letras);
            // los dígitos se escriben de verdad en "real" y en pantalla solo se ven puntos
            var box = new TextBox { MaxLength = maxLength * 2, InputScope = new InputScope() };
            box.InputScope.Names.Add(new InputScopeName(InputScopeNameValue.Number));
            string real = "";
            bool updating = false;
            box.TextChanged += (s, a) =>
            {
                if (updating) return;
                updating = true;
                string text = box.Text ?? "";
                string rebuilt = "";
                for (int i = 0; i < text.Length; i++)
                {
                    char ch = text[i];
                    if (ch == '\u25CF') { if (i < real.Length) rebuilt += real[i]; }
                    else if (ch >= '0' && ch <= '9') rebuilt += ch;
                }
                if (rebuilt.Length > maxLength) rebuilt = rebuilt.Substring(0, maxLength);
                real = rebuilt;
                box.Text = new string('\u25CF', real.Length);
                box.SelectionStart = real.Length;
                updating = false;
            };

            var error = new TextBlock
            {
                Foreground = new SolidColorBrush(Colors.OrangeRed),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
            panel.Children.Add(box);
            panel.Children.Add(error);

            var dialog = new ContentDialog
            {
                Title = title,
                Content = panel,
                PrimaryButtonText = Loc.T("Aceptar"),
                SecondaryButtonText = Loc.T("Cancelar"),
                RequestedTheme = ThemeManager.Element
            };
            dialog.Opened += (s, a) => box.Focus(FocusState.Programmatic);
            dialog.PrimaryButtonClick += (s, a) =>
            {
                if (!IsDigits(real, minLength, maxLength))
                {
                    a.Cancel = true;
                    error.Text = minLength == maxLength
                        ? Loc.F("El PIN debe tener {0} dígitos.", minLength)
                        : Loc.F("El PIN debe tener de {0} a {1} dígitos.", minLength, maxLength);
                    error.Visibility = Visibility.Visible;
                }
            };

            ContentDialogResult result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary ? real : null;
        }

        public static async Task<bool> CreateFlowAsync()
        {
            string first = await PromptAsync(Loc.T("Crear PIN"), Loc.F("Elige un PIN de {0} a {1} dígitos.", MinLength, MaxLength), MinLength, MaxLength);
            if (first == null) return false;

            string second = await PromptAsync(Loc.T("Confirmar PIN"), Loc.T("Escribe el PIN otra vez."), first.Length, first.Length);
            if (second == null) return false;

            if (first != second)
            {
                await FileOps.MessageAsync(Loc.T("Los PIN no coinciden. Inténtalo de nuevo."), Loc.T("Crear PIN"));
                return false;
            }

            Save(first);
            return true;
        }

        public static async Task<bool> VerifyFlowAsync(string message)
        {
            if (WaitSeconds > 0)
            {
                await FileOps.MessageAsync(Loc.F("Demasiados intentos. Espera {0} segundos.", WaitSeconds), Loc.T("PIN incorrecto"));
                return false;
            }

            string pin = await PromptAsync(Loc.T("PIN actual"), message, Length, Length);
            if (pin == null) return false;

            if (Verify(pin)) return true;

            await FileOps.MessageAsync(WaitSeconds > 0 ? Loc.F("Demasiados intentos. Espera {0} segundos.", WaitSeconds) : Loc.T("PIN incorrecto"), Loc.T("PIN actual"));
            return false;
        }
    }
}
