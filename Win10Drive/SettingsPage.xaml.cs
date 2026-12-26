using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.System.Display;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    public sealed partial class SettingsPage : Page
    {
        private bool _loadingLanguage;
        private long[] _quota;   // total, usado, libre
        private bool _loadingPin;
        private bool _loadingLock;
        private bool _loadingBio;
        private bool _loadingTheme;
        private bool _loadingSync;
        private DisplayRequest _display;

        public SettingsPage()
        {
            this.InitializeComponent();
            TestsPanel.Visibility = AppSettings.DevTools ? Visibility.Visible : Visibility.Collapsed;

            LanguageCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Usar lenguaje del sistema"), Tag = "auto" });
            foreach (string minutes in new[] { "0", "1", "2", "5" }) PinLockCombo.Items.Add(new ComboBoxItem { Tag = minutes });

            for (int i = 0; i < Loc.Codes.Length; i++)
            {
                LanguageCombo.Items.Add(new ComboBoxItem { Content = Loc.Names[i], Tag = Loc.Codes[i] });
            }
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _loadingTheme = true;
            ThemeLight.IsChecked = AppSettings.Theme == "light";
            ThemeDark.IsChecked = AppSettings.Theme == "dark";
            ThemeSystem.IsChecked = AppSettings.Theme != "light" && AppSettings.Theme != "dark";
            _loadingTheme = false;

            _loadingLanguage = true;
            LanguageCombo.SelectedIndex = Loc.UsesSystem ? 0 : Math.Max(0, Array.IndexOf(Loc.Codes, Loc.Code) + 1);
            _loadingLanguage = false;

            ApplyLanguage();
            Refresh();
            RefreshPin();

            _loadingSync = true;
            SyncAutoSwitch.IsOn = SyncStore.Auto;
            SyncWifiSwitch.IsOn = SyncStore.WifiOnly;
            _loadingSync = false;
            SyncEngine.Changed += OnSyncChanged;
            UpdateSyncState();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            SyncEngine.Changed -= OnSyncChanged;
            ReleaseDisplay();
        }

        // Versión del paquete (la que está en Package.appxmanifest): cambia sola al cambiarla allí
        private static string AppVersion()
        {
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                return v.Major + "." + v.Minor + "." + v.Build + "." + v.Revision;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private void ApplyLanguage()
        {
            TitleBlock.Text = Loc.T("Configuración");
            StorageHeader.Text = Loc.T("Almacenamiento de OneDrive");
            ThemeHeader.Text = Loc.T("Tema");
            ThemeHint.Text = Loc.T("Para que todos los menús cambien por completo, cierra y vuelve a abrir la app.");
            ThemeLight.Content = Loc.T("Claro");
            ThemeDark.Content = Loc.T("Oscuro");
            ThemeSystem.Content = Loc.T("Usar configuración del sistema");
            SyncHeader.Text = Loc.T("Sincronización");
            SyncIntro.Text = Loc.T("Elige las carpetas que se sincronizarán con OneDrive. Quitarlas no borra el contenido subido a la nube.");
            SyncManageButton.Content = Loc.T("Gestionar carpetas");
            SyncAutoSwitch.Header = Loc.T("Sincronizar automáticamente");
            SyncAutoHint.Text = Loc.T("Se sincroniza al abrir la app y cada 15 minutos o más en segundo plano, cuando Windows lo permite.");
            SyncWifiSwitch.Header = Loc.T("Solo con Wi-Fi");
            SyncAutoSwitch.OnContent = SyncWifiSwitch.OnContent = Loc.T("Activado");
            SyncAutoSwitch.OffContent = SyncWifiSwitch.OffContent = Loc.T("Desactivado");
            CacheHeader.Text = Loc.T("Caché");
            CacheHint.Text = Loc.T("Las miniaturas y las listas de Fotos, Videos y Documentos se guardan en el teléfono para abrir más rápido.");
            ClearCacheButton.Content = Loc.T("Limpiar caché");
            TestsHeader.Text = Loc.T("Pruebas internas");
            PerfButton.Content = Loc.T("Ver tiempos");
            TestsHint.Text = Loc.T("Mide cuánto tarda cada proceso de la app desde que se abre.");
            var ignoredCache = RefreshCacheSizeAsync();
            SecurityHeader.Text = Loc.T("Seguridad");
            PinSwitch.OnContent = Loc.T("Activado");
            PinSwitch.OffContent = Loc.T("Desactivado");
            BiometricSwitch.OnContent = Loc.T("Activado");
            BiometricSwitch.OffContent = Loc.T("Desactivado");
            PinSwitch.Header = Loc.T("Bloquear con PIN");
            PinHint.Text = Loc.T("Se pide el PIN al abrir la app y al volver a ella después de un rato.");
            ChangePinButton.Content = Loc.T("Cambiar PIN");
            BiometricSwitch.Header = Loc.T("Desbloquear con Windows Hello");
            BiometricHint.Text = Loc.T("Usa el iris o la huella si tu teléfono los tiene configurados. El PIN sigue disponible siempre.");
            PinLockCombo.Header = Loc.T("Bloquear la app");
            foreach (ComboBoxItem item in PinLockCombo.Items)
            {
                string tag = (string)item.Tag;
                item.Content = tag == "0" ? Loc.T("Al salir de la app") : (tag == "1" ? Loc.T("Después de 1 minuto") : Loc.F("Después de {0} minutos", tag));
            }
            LanguageHeader.Text = Loc.T("Idioma");
            var systemItem = LanguageCombo.Items[0] as ComboBoxItem;
            if (systemItem != null) systemItem.Content = Loc.T("Usar lenguaje del sistema");
            AboutHeader.Text = Loc.T("Acerca de");
            AboutText.Text = Loc.T("Permite el acceso a OneDrive como en los viejos tiempos.");
            AboutDeveloper.Text = Loc.T("Desarrollador:") + " ArtVild";
            AboutVersion.Text = Loc.T("Versión:") + " " + AppVersion();
            ShowStorageText();
        }

        private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double width = Math.Max(160, (e.NewSize.Width - 40) * 0.6);
            PinLockCombo.Width = width;
            LanguageCombo.Width = width;
        }

        private async Task RefreshCacheSizeAsync()
        {
            try
            {
                long bytes = await ThumbnailStore.GetSizeAsync();
                CacheSizeText.Text = Loc.F("Guardado en el teléfono: {0}", DriveEntry.FormatSize(bytes));
            }
            catch (Exception) { }
        }

        // Tocar 5 veces seguidas "Win10Drive" muestra u oculta las pruebas internas
        private int _aboutTaps;
        private DateTime _lastAboutTap = DateTime.MinValue;

        private void AboutTitle_Tapped(object sender, TappedRoutedEventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            _aboutTaps = (now - _lastAboutTap).TotalSeconds > 2 ? 1 : _aboutTaps + 1;
            _lastAboutTap = now;
            if (_aboutTaps < 5) return;

            _aboutTaps = 0;
            AppSettings.DevTools = !AppSettings.DevTools;
            TestsPanel.Visibility = AppSettings.DevTools ? Visibility.Visible : Visibility.Collapsed;
            FileOps.ShowToast("Win10Drive", Loc.T("Pruebas internas") + ": " + Loc.T(AppSettings.DevTools ? "Activado" : "Desactivado"));
        }

        private async void Perf_Click(object sender, RoutedEventArgs e)
        {
            await FileOps.ShowPerfAsync();
        }

        private async void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            ClearCacheButton.IsEnabled = false;
            try
            {
                await ThumbnailStore.ClearAsync();
                await RefreshCacheSizeAsync();
            }
            finally
            {
                ClearCacheButton.IsEnabled = true;
            }
        }

        private void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (_loadingTheme) return;

            var option = sender as RadioButton;
            if (option == null || option.Tag == null) return;

            AppSettings.Theme = (string)option.Tag;
            ThemeManager.ApplyToWindow();
        }

        private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingLanguage) return;

            var item = LanguageCombo.SelectedItem as ComboBoxItem;
            if (item == null) return;

            Loc.Set((string)item.Tag);
            ApplyLanguage();
            Refresh();
        }

        private void RefreshPin()
        {
            _loadingPin = true;
            PinSwitch.IsOn = PinLock.IsEnabled;
            _loadingPin = false;
            ChangePinButton.Visibility = PinLock.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            PinLockCombo.Visibility = PinLock.IsEnabled ? Visibility.Visible : Visibility.Collapsed;

            var ignoredBio = RefreshBiometricAsync();

            _loadingLock = true;
            PinLockCombo.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { 0, 1, 2, 5 }, PinLock.LockAfterMinutes));
            _loadingLock = false;
        }

        private async void PinSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingPin) return;

            bool wantOn = PinSwitch.IsOn;
            bool done;
            try
            {
                if (wantOn)
                {
                    done = await PinLock.CreateFlowAsync();
                }
                else
                {
                    done = await PinLock.VerifyFlowAsync(Loc.T("Escribe tu PIN para desactivar el bloqueo."));
                    if (done) PinLock.Clear();
                }
            }
            catch (Exception)
            {
                done = false;
            }

            RefreshPin();   // si se canceló, el interruptor vuelve a su estado real
        }

        // Windows Hello: solo aparece si el PIN está activado y el teléfono lo tiene disponible
        private async Task RefreshBiometricAsync()
        {
            bool show = PinLock.IsEnabled && await PinLock.IsBiometricAvailableAsync();

            _loadingBio = true;
            BiometricSwitch.IsOn = show && PinLock.BiometricEnabled;
            _loadingBio = false;

            BiometricSwitch.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            BiometricHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void BiometricSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingBio) return;

            if (BiometricSwitch.IsOn)
            {
                // Se comprueba una vez para confirmar que funciona
                PinLock.BiometricEnabled = await PinLock.VerifyBiometricAsync(Loc.T("Desbloquea Win10Drive"));
            }
            else
            {
                PinLock.BiometricEnabled = false;
            }

            await RefreshBiometricAsync();
        }

        private void PinLockCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingLock) return;

            var item = PinLockCombo.SelectedItem as ComboBoxItem;
            if (item != null) PinLock.LockAfterMinutes = int.Parse((string)item.Tag);
        }

        private async void ChangePin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (await PinLock.VerifyFlowAsync(Loc.T("Escribe tu PIN actual.")))
                {
                    await PinLock.CreateFlowAsync();
                }
            }
            catch (Exception) { }
            RefreshPin();
        }

        private void Refresh()
        {
            bool signedIn = OneDriveAuth.IsSignedIn;
            AccountStateText.Text = signedIn ? Loc.T("Sesión iniciada.") : Loc.T("No has iniciado sesión.");
            AccountButton.Content = signedIn ? Loc.T("Cerrar sesión") : Loc.T("Iniciar sesión");
            AccountError.Visibility = Visibility.Collapsed;

            StoragePanel.Visibility = Visibility.Collapsed;
            if (signedIn)
            {
                var ignored = LoadStorageAsync();
            }
        }

        private async Task LoadStorageAsync()
        {
            try
            {
                long[] quota = await Graph.GetQuotaAsync();
                if (quota == null || !OneDriveAuth.IsSignedIn) return;

                StorageBar.Value = Math.Min(1.0, (double)quota[1] / quota[0]);
                _quota = quota;
                ShowStorageText();
                StoragePanel.Visibility = Visibility.Visible;
            }
            catch (Exception) { }
        }

        private void ShowStorageText()
        {
            if (_quota == null || _quota[0] <= 0) return;
            StorageText.Text = Loc.F("{0} usados de {1} ({2} libres)",
                DriveEntry.FormatSize(_quota[1]), DriveEntry.FormatSize(_quota[0]), DriveEntry.FormatSize(_quota[2]));
        }

        private async void AccountButton_Click(object sender, RoutedEventArgs e)
        {
            AccountButton.IsEnabled = false;
            try
            {
                if (OneDriveAuth.IsSignedIn)
                {
                    bool confirmed = await FileOps.ConfirmAsync(Loc.T("¿Cerrar la sesión de OneDrive en este teléfono?"), Loc.T("Cerrar sesión"), Loc.T("Cerrar sesión"));
                    if (confirmed)
                    {
                        OneDriveAuth.SignOut();
                        var ignored = ThumbnailStore.ClearAsync();
                    }
                }
                else
                {
                    SignInResult result = await OneDriveAuth.SignInAsync();
                    if (!result.Success && !result.Cancelled)
                    {
                        AccountError.Text = result.Error ?? Loc.T("No se pudo iniciar sesión.");
                        AccountError.Visibility = Visibility.Visible;
                    }
                }
            }
            finally
            {
                AccountButton.IsEnabled = true;
                Refresh();
            }
        }

        private void OnSyncChanged()
        {
            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                UpdateSyncState();
            });
        }

        private void UpdateSyncState()
        {
            bool running = SyncEngine.Running;
            SyncRunButton.Content = Loc.T(running ? "Detener" : "Sincronizar ahora");
            SyncRunButton.IsEnabled = running || SyncStore.Folders.Count > 0;
            SyncManageButton.IsEnabled = !running;
            int count = SyncStore.Folders.Count;
            SyncCountText.Text = count == 0 ? Loc.T("No hay carpetas elegidas.") : count == 1 ? Loc.T("1 carpeta") : Loc.F("{0} carpetas", count);
            SyncProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            SyncProgress.IsIndeterminate = running && SyncEngine.Total == 0;
            SyncProgress.Value = SyncEngine.Fraction;
            int errors = SyncEngine.Failures.Count;
            SyncErrorsButton.Visibility = (!running && errors > 0) ? Visibility.Visible : Visibility.Collapsed;
            SyncErrorsButton.Content = Loc.F("Ver errores ({0})", errors);
            SyncStatusText.Text = SyncEngine.Status ?? "";

            long ticks = SyncStore.LastRunTicks;
            SyncLastText.Text = (!running && ticks > 0)
                ? Loc.F("Última sincronización: {0}", new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("g", Loc.Culture))
                : "";

        }

        private async void SyncErrors_Click(object sender, RoutedEventArgs e)
        {
            string report = string.Join("\n\n", SyncEngine.Failures.Select(f => f.Path + "\n" + f.Reason));
            var text = new TextBlock { Text = report, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

            var dialog = new ContentDialog
            {
                Title = Loc.T("Errores de sincronización"),
                Content = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                PrimaryButtonText = Loc.T("Copiar"),
                CloseButtonText = Loc.T("Cerrar"),
                RequestedTheme = ThemeManager.Element,
                FullSizeDesired = true
            };
            dialog.PrimaryButtonClick += (s, a) =>
            {
                a.Cancel = true;
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(report);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            };

            try { await dialog.ShowAsync(); }
            catch (Exception) { }
        }

        private void SyncManage_Click(object sender, RoutedEventArgs e)
        {
            Frame.Navigate(typeof(SyncFoldersPage));
        }

        private void SyncRun_Click(object sender, RoutedEventArgs e)
        {
            if (SyncEngine.Running) SyncEngine.Cancel();
            else StartSyncRun();
        }

        private async void StartSyncRun()
        {
            if (SyncEngine.Running) return;

            try
            {
                if (_display == null) _display = new DisplayRequest();
                _display.RequestActive();   // la pantalla no se apaga mientras se sube (si se apaga, Windows detiene la app)
            }
            catch (Exception) { _display = null; }

            var task = SyncEngine.RunAsync();
            UpdateSyncState();
            await task;
            ReleaseDisplay();
            UpdateSyncState();
        }

        private void ReleaseDisplay()
        {
            if (_display == null) return;
            try { _display.RequestRelease(); }
            catch (Exception) { }
            _display = null;
        }

        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            AppDrawer.Toggle();
        }

        private void SyncAuto_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingSync) return;
            SyncStore.Auto = SyncAutoSwitch.IsOn;
            var reg = SyncBackground.UpdateRegistrationAsync();
        }

        private void SyncWifi_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loadingSync) SyncStore.WifiOnly = SyncWifiSwitch.IsOn;
        }
    }
}
