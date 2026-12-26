using System;
using System.Linq;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.System.Display;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    // Sincronización: el usuario elige carpetas del teléfono o de la tarjeta SD y se suben a OneDrive
    public sealed partial class SyncPage : Page
    {
        private bool _loading;
        private DisplayRequest _display;

        public SyncPage()
        {
            this.InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            TitleBlock.Text = Loc.T("Sincronización");
            IntroText.Text = Loc.T("Elige carpetas del teléfono o de la tarjeta SD para subirlas a OneDrive. Lo que ya esté en OneDrive se omite y quitar una carpeta de la lista no borra nada.");
            AddLabel.Text = Loc.T("Añadir carpeta");
            EmptyText.Text = Loc.T("No hay carpetas elegidas.");
            AutoSwitch.Header = Loc.T("Sincronizar al abrir la app");
            WifiSwitch.Header = Loc.T("Solo con Wi-Fi");
            AutoSwitch.OnContent = WifiSwitch.OnContent = Loc.T("Activado");
            AutoSwitch.OffContent = WifiSwitch.OffContent = Loc.T("Desactivado");

            _loading = true;
            AutoSwitch.IsOn = SyncStore.Auto;
            WifiSwitch.IsOn = SyncStore.WifiOnly;
            _loading = false;

            SyncEngine.Changed += OnEngineChanged;
            BuildList();
            UpdateState();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            SyncEngine.Changed -= OnEngineChanged;
            ReleaseDisplay();
        }

        private void OnEngineChanged()
        {
            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                UpdateState();
                if (!SyncEngine.Running) BuildList();   // por si cambió el nombre de la carpeta de destino
            });
        }

        private void UpdateState()
        {
            bool running = SyncEngine.Running;
            SyncButton.Content = Loc.T(running ? "Detener" : "Sincronizar ahora");
            SyncButton.IsEnabled = running || SyncStore.Folders.Count > 0;
            AddButton.IsEnabled = !running;
            Progress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = SyncEngine.Status ?? "";

            long ticks = SyncStore.LastRunTicks;
            LastText.Text = (!running && ticks > 0)
                ? Loc.F("Última sincronización: {0}", new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("g", Loc.Culture))
                : "";

            foreach (UIElement child in FoldersPanel.Children)
            {
                var grid = child as Grid;
                if (grid != null && grid.Children.Count > 1) ((Button)grid.Children[1]).IsEnabled = !running;
            }
        }

        private void BuildList()
        {
            FoldersPanel.Children.Clear();
            EmptyText.Visibility = SyncStore.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (SyncFolder folder in SyncStore.Folders.ToList())
            {
                SyncFolder current = folder;

                var texts = new StackPanel();
                texts.Children.Add(new TextBlock { Text = folder.Name, FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis });
                texts.Children.Add(new TextBlock { Text = folder.Path, FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
                texts.Children.Add(new TextBlock
                {
                    Text = "OneDrive › " + folder.DestinationText(), FontSize = 12,
                    Foreground = (Windows.UI.Xaml.Media.Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"]
                });

                var remove = new Button
                {
                    Content = new FontIcon { FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"), Glyph = "", FontSize = 16 },
                    Background = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0), Width = 44, Height = 44,
                    VerticalAlignment = VerticalAlignment.Top, IsEnabled = !SyncEngine.Running
                };
                remove.Click += (s, e) =>
                {
                    SyncStore.Remove(current);
                    BuildList();
                    UpdateState();
                };

                var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(texts);
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                FoldersPanel.Children.Add(row);
            }
        }

        private async void AddButton_Click(object sender, RoutedEventArgs e)
        {
            PinLock.ExpectExternalApp();
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");

            StorageFolder chosen = await picker.PickSingleFolderAsync();
            if (chosen == null) return;

            if (SyncStore.Folders.Any(f => string.Equals(f.Path, chosen.Path, StringComparison.OrdinalIgnoreCase)))
            {
                await FileOps.MessageAsync(Loc.T("Esa carpeta ya está en la lista."), Loc.T("Sincronización"));
                return;
            }

            string name = Graph.SafeName(chosen.Name ?? "").Trim();
            if (name.Length == 0) name = "SD";

            SyncStore.Folders.Add(new SyncFolder
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Path = chosen.Path,
                Token = StorageApplicationPermissions.FutureAccessList.Add(chosen),
                Dest = SyncStore.Classify(name)
            });
            SyncStore.Save();
            BuildList();
            StartRun();
        }

        private void SyncButton_Click(object sender, RoutedEventArgs e)
        {
            if (SyncEngine.Running) SyncEngine.Cancel();
            else StartRun();
        }

        private async void StartRun()
        {
            if (SyncEngine.Running) return;

            try
            {
                if (_display == null) _display = new DisplayRequest();
                _display.RequestActive();   // la pantalla no se apaga mientras se sube (si se apaga, Windows detiene la app)
            }
            catch (Exception) { _display = null; }

            var task = SyncEngine.RunAsync();
            UpdateState();
            await task;
            ReleaseDisplay();
            UpdateState();
        }

        private void ReleaseDisplay()
        {
            if (_display == null) return;
            try { _display.RequestRelease(); }
            catch (Exception) { }
            _display = null;
        }

        private void AutoSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loading) SyncStore.Auto = AutoSwitch.IsOn;
        }

        private void WifiSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_loading) SyncStore.WifiOnly = WifiSwitch.IsOn;
        }
    }
}
