using System;
using System.Linq;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    // Gestionar carpetas: lista de las carpetas del teléfono o de la tarjeta SD que se sincronizan con OneDrive
    public sealed partial class SyncFoldersPage : Page
    {
        public SyncFoldersPage()
        {
            this.InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            TitleBlock.Text = Loc.T("Gestionar carpetas");
            AddLabel.Text = Loc.T("Añadir carpeta");
            EmptyText.Text = Loc.T("No hay carpetas elegidas.");
            BuildList();
        }

        private void BuildList()
        {
            FoldersPanel.Children.Clear();
            EmptyText.Visibility = SyncStore.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            Brush accent = (Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"];

            foreach (SyncFolder folder in SyncStore.Folders.ToList())
            {
                SyncFolder current = folder;

                var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(new TextBlock { Text = folder.Name, FontSize = 20, TextTrimming = TextTrimming.CharacterEllipsis });
                texts.Children.Add(new TextBlock { Text = folder.Path, FontSize = 13, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
                texts.Children.Add(new TextBlock { Text = "OneDrive › " + folder.DestinationText(), FontSize = 13, Foreground = accent });

                var icon = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "", FontSize = 24,
                    Margin = new Thickness(0, 2, 16, 0), VerticalAlignment = VerticalAlignment.Top
                };

                var row = new Grid { Background = new SolidColorBrush(Windows.UI.Colors.Transparent), Margin = new Thickness(0, 0, 0, 18) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(icon);
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);

                // Tocar o mantener presionada una carpeta ofrece quitarla de la lista (no borra nada)
                row.Tapped += (s, e) => ShowRemoveMenu(row, current);
                row.Holding += (s, e) => { if (e.HoldingState == Windows.UI.Input.HoldingState.Started) ShowRemoveMenu(row, current); };
                FoldersPanel.Children.Add(row);
            }
        }

        private async void ShowRemoveMenu(FrameworkElement anchor, SyncFolder folder)
        {
            if (SyncEngine.Running)
            {
                await FileOps.MessageAsync(Loc.T("Hay otra operación en curso. Espera a que termine."), Loc.T("Gestionar carpetas"));
                return;
            }

            var item = new MenuFlyoutItem { Text = Loc.T("Quitar de la lista") };
            item.Click += (s, e) =>
            {
                SyncStore.Remove(folder);
                var reg = SyncBackground.UpdateRegistrationAsync();
                BuildList();
            };
            var menu = new MenuFlyout();
            menu.Items.Add(item);
            menu.ShowAt(anchor);
        }

        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            AppDrawer.Toggle();
        }

        private async void AddRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (SyncEngine.Running)
            {
                await FileOps.MessageAsync(Loc.T("Hay otra operación en curso. Espera a que termine."), Loc.T("Gestionar carpetas"));
                return;
            }

            PinLock.ExpectExternalApp();
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");

            StorageFolder chosen = await picker.PickSingleFolderAsync();
            if (chosen == null) return;

            if (SyncStore.Folders.Any(f => string.Equals(f.Path, chosen.Path, StringComparison.OrdinalIgnoreCase)))
            {
                await FileOps.MessageAsync(Loc.T("Esa carpeta ya está en la lista."), Loc.T("Gestionar carpetas"));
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
            var reg = SyncBackground.UpdateRegistrationAsync();
            BuildList();
        }
    }
}
