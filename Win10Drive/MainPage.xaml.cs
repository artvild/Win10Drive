using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    public sealed partial class MainPage : Page, IBackInterceptor
    {
        private const string RootTitle = "OneDrive";

        private sealed class Crumb
        {
            public string Id;
            public string Name;
        }

        private readonly List<Crumb> _path = new List<Crumb>();                  // vacío = raíz
        private readonly Dictionary<string, List<DriveEntry>> _cache = new Dictionary<string, List<DriveEntry>>();
        private ObservableCollection<DriveEntry> _items = new ObservableCollection<DriveEntry>();
        private List<DriveEntry> _searchResults;

        private bool _started;
        private bool _gridMode;
        private bool _selectionMode;
        private bool _searchMode;

        private enum Section { All, Photos, Videos, Docs }
        private Section _section = Section.All;
        private bool _loadingNow;
        private int _loadTicket;

        private CancellationTokenSource _busyCts;
        private Func<Task> _messageAction;

        private DataTransferManager _dataTransferManager;
        private List<DriveEntry> _shareEntries;
        private bool _shareLinks;
        private List<string> _shareUrls;   // vínculos ya creados antes de abrir la lista de apps

        public MainPage()
        {
            this.InitializeComponent();
            Instance = this;

            // La pantalla se conserva al abrir una foto: al volver está todo igual
            this.NavigationCacheMode = NavigationCacheMode.Enabled;

            _gridMode = AppSettings.GridMode;
            BindItems();
            ApplyLanguage();
            HookHold(ItemsList);
            HookHold(ItemsGrid);
            ConfigureCommandBar();
            Perf.Mark("MainPage: creada");
            UpdateCommandBar();
        }

        private string _lang;

        private void ApplyLanguage()
        {
            _lang = Loc.Code;

            SearchBox.PlaceholderText = Loc.T("Buscar en OneDrive");

            UploadButton.Label = Loc.T("Subir");
            SortButton.Label = Loc.T("Ordenar");
            SelectButton.Label = Loc.T("Seleccionar");
            DownloadSelectedButton.Label = Loc.T("Descargar");
            ShareSelectedButton.Label = Loc.T("Compartir");
            MoveSelectedButton.Label = Loc.T("Mover");
            RenameSelectedButton.Label = Loc.T("Renombrar");
            DeleteSelectedButton.Label = Loc.T("Eliminar");
            CancelSelectionButton.Label = Loc.T("Cancelar");
            SearchButton.Label = Loc.T("Buscar");
            NewFolderButton.Label = Loc.T("Nueva carpeta");
            RefreshButton.Label = Loc.T("Recargar");

            UploadMediaItem.Text = Loc.T("Fotos y videos");
            UploadFilesItem.Text = Loc.T("Archivos");
            ShareFilesItem.Text = Loc.T("Enviar archivos");
            ShareLinkItem.Text = Loc.T("Enviar vínculo");
            BusyCancelButton.Content = Loc.T("Cancelar");

            ApplyViewMode();
            UpdateHeader();
        }

        private void ConfigureCommandBar()
        {
            try
            {
                if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.UI.Xaml.Controls.CommandBar", "DefaultLabelPosition"))
                {
                    MainCommandBar.DefaultLabelPosition = CommandBarDefaultLabelPosition.Bottom;
                }
            }
            catch (Exception) { }
        }

        private string CurrentFolderId
        {
            get { return _path.Count == 0 ? null : _path[_path.Count - 1].Id; }
        }

        private string CurrentKey
        {
            get { return _section != Section.All ? _section.ToString() : (CurrentFolderId ?? "root"); }
        }

        private ListViewBase ActiveView
        {
            get { return _gridMode ? (ListViewBase)ItemsGrid : ItemsList; }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Perf.Mark("MainPage: OnNavigatedTo");

            CancelHold();

            _dataTransferManager = DataTransferManager.GetForCurrentView();
            _dataTransferManager.DataRequested += OnDataRequested;

            if (!_started)
            {
                _started = true;
                await StartAsync();
            }
            else if (_lang != Loc.Code)
            {
                // Se cambió el idioma en Configuración: se reescribe todo y se recarga la lista
                ApplyLanguage();
                await ResetForAccountAsync();
            }
            else if (_accountKey != CurrentAccountKey())
            {
                await ResetForAccountAsync();
            }
            else
            {
                RemoveDeleted();   // lo que se eliminó en el visor

                if (FileOps.ListChanged)
                {
                    // Algo se renombró o se movió en el visor: se vuelve a leer lo que se está viendo
                    FileOps.ListChanged = false;
                    _cache.Clear();
                    if (_searchMode) await RunSearchAsync(SearchBox.Text.Trim());
                    else await LoadFolderAsync(true);
                }
            }

            ApplyPendingSection();   // si se llegó desde el menú lateral eligiendo Fotos, Videos, etc.
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);

            if (_dataTransferManager != null)
            {
                _dataTransferManager.DataRequested -= OnDataRequested;
            }
        }

        private async Task StartAsync()
        {
            long started = Perf.Now;
            UpdateDrawerHighlight();
            UpdateAccountUi();
            Perf.Mark("Inicio: menú y cuenta listos", started);
            if (OneDriveAuth.IsSignedIn)
            {
                UpdateHeader();
                await LoadFolderAsync(false);
                Perf.Mark("Inicio: carga inicial terminada", started);
            }
            else
            {
                ShowSignIn(null);
            }
        }

        // "Atrás": primero cierra el menú, luego la selección, luego la búsqueda y después sube de carpeta
        public bool TryHandleBack()
        {
            if (_selectionMode)
            {
                SetSelectionMode(false);
                return true;
            }
            if (_searchMode)
            {
                var ignoredSearch = ExitSearchAsync();
                return true;
            }
            if (_path.Count > 0)
            {
                GoToDepth(_path.Count - 1);
                return true;
            }
            if (_section != Section.All)
            {
                var ignoredSection = GoToSectionAsync(Section.All);
                return true;
            }
            return false;
        }

        private void BindItems()
        {
            ItemsList.ItemsSource = _items;
            ItemsGrid.ItemsSource = _items;
        }

        private void ShowMessage(string text, string buttonText, Func<Task> action)
        {
            MessageText.Text = text;
            _messageAction = action;
            MessageButton.Content = buttonText;
            MessageButton.Visibility = buttonText == null ? Visibility.Collapsed : Visibility.Visible;
            Motion.Show(MessagePanel);
        }

        private void HideMessage()
        {
            Motion.Hide(MessagePanel);
            _messageAction = null;
        }

        private async void MessageButton_Click(object sender, RoutedEventArgs e)
        {
            Func<Task> action = _messageAction;
            if (action != null) await action();
        }

        private void SetLoading(bool loading)
        {
            _loadingNow = loading;
            LoadingRing.IsActive = loading;
            Motion.SetVisible(LoadingRing, loading);
        }

        private void ShowSignIn(string note)
        {
            _items = new ObservableCollection<DriveEntry>();
            BindItems();
            SetLoading(false);
            ShowMessage((note != null ? note + "\n\n" : "") +
                        Loc.T("Inicia sesión con tu cuenta Microsoft para ver tus archivos de OneDrive."),
                        Loc.T("Iniciar sesión"), SignInAsync);
            UpdateCommandBar();
        }

        private async Task SignInAsync()
        {
            MessageButton.IsEnabled = false;
            try
            {
                SignInResult result = await OneDriveAuth.SignInAsync();
                if (result.Success)
                {
                    UpdateAccountUi();
                    _cache.Clear();
                    _path.Clear();
                    UpdateHeader();
                    await LoadFolderAsync(true);
                }
                else if (!result.Cancelled)
                {
                    await FileOps.MessageAsync(result.Error ?? Loc.T("No se pudo iniciar sesión."), "OneDrive");
                }
            }
            finally
            {
                MessageButton.IsEnabled = true;
            }
        }

        private void UpdateAccountUi()
        {
            _accountKey = CurrentAccountKey();
            AppDrawer.Invalidate();   // el menú lateral vuelve a leer nombre y foto la próxima vez que se abra
        }

        private string _accountKey;

        private static string CurrentAccountKey()
        {
            return OneDriveAuth.IsSignedIn ? "in:" + (OneDriveAuth.UserName ?? "") : "out";
        }

        // Al volver de Configuración: si se inició o cerró sesión, la pantalla se reinicia
        private async Task ResetForAccountAsync()
        {
            _cache.Clear();
            _path.Clear();
            _section = Section.All;
            UpdateDrawerHighlight();
            _searchMode = false;
            _searchResults = null;
            SearchBox.Text = "";
            ApplySearchUi();
            SetSelectionMode(false);
            UpdateAccountUi();
            UpdateHeader();

            if (OneDriveAuth.IsSignedIn) await LoadFolderAsync(true);
            else ShowSignIn(null);
        }

        private void UpdateHeader()
        {
            if (_section == Section.Photos) TitleText.Text = Loc.T("Fotos");
            else if (_section == Section.Docs) TitleText.Text = Loc.T("Documentos");
            else if (_section == Section.Videos) TitleText.Text = Loc.T("Videos");
            else TitleText.Text = _path.Count == 0 ? RootTitle : _path[_path.Count - 1].Name;

            // Secciones Todos los archivos: ruta tocable. Fotos, Videos y Documentos: solo el título
            bool crumbs = !_searchMode && _section == Section.All;
            CrumbScroll.Visibility = crumbs ? Visibility.Visible : Visibility.Collapsed;
            TitleText.Visibility = (!_searchMode && !crumbs) ? Visibility.Visible : Visibility.Collapsed;
            UpButton.Visibility = (crumbs && _path.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            if (crumbs) BuildCrumbs();
        }

        private void BuildCrumbs()
        {
            CrumbPanel.Children.Clear();
            for (int i = 0; i <= _path.Count; i++)
            {
                string name = i == 0 ? RootTitle : _path[i - 1].Name;
                bool last = i == _path.Count;

                if (i > 0)
                {
                    CrumbPanel.Children.Add(new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE76C", FontSize = 12,
                        Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center
                    });
                }

                var label = new TextBlock
                {
                    Text = name, FontSize = 19, VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = last ? Windows.UI.Text.FontWeights.SemiBold : Windows.UI.Text.FontWeights.Normal,
                    Opacity = last ? 1.0 : 0.75
                };

                if (last)
                {
                    label.Margin = new Thickness(10, 0, 12, 0);
                    CrumbPanel.Children.Add(label);
                }
                else
                {
                    int keep = i;   // cuántas carpetas de la ruta se conservan al tocar este tramo
                    var button = new Button
                    {
                        Content = label, Background = new SolidColorBrush(Windows.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                        MinWidth = 0, Height = 48, Padding = new Thickness(10, 0, 10, 0)
                    };
                    button.Click += (s, e) => GoToDepth(keep);
                    CrumbPanel.Children.Add(button);
                }
            }

            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                CrumbScroll.UpdateLayout();
                CrumbScroll.ChangeView(CrumbScroll.ScrollableWidth, null, null, true);   // siempre se ve el final de la ruta
            });
        }

        private void GoToDepth(int keep)
        {
            if (keep < 0 || keep >= _path.Count) return;
            _path.RemoveRange(keep, _path.Count - keep);
            UpdateHeader();
            var ignoredLoad = LoadFolderAsync(false);
        }

        private void UpButton_Click(object sender, RoutedEventArgs e)
        {
            GoToDepth(_path.Count - 1);
        }

        private async Task LoadFolderAsync(bool force)
        {
            SetSelectionMode(false);

            string key = CurrentKey;
            string folderId = CurrentFolderId;
            long loadStarted = Perf.Now;
            Perf.Mark("Carga de " + key + (force ? " (forzada)" : ""));

            List<DriveEntry> cached;
            if (!force && _cache.TryGetValue(key, out cached))
            {
                _loadTicket++;   // cancela cualquier carga anterior
                SetLoading(false);
                ShowEntries(cached);
                Perf.Mark("Carga: lista tomada de la memoria (" + cached.Count + ")", loadStarted);
                return;
            }

            int ticket = ++_loadTicket;
            HideMessage();

            // Carpetas, Fotos, Videos y Documentos: primero se muestra la lista guardada la vez anterior y luego se actualiza
            string storeKey = _section == Section.Photos ? "photos" : _section == Section.Videos ? "videos" : _section == Section.Docs ? "docs"
                : "f_" + Graph.SafeName(folderId ?? "root");
            if (force && _section != Section.All) Graph.InvalidateAll();
            List<DriveEntry> stored = null;
            if (!force && storeKey != null && !_searchMode)
            {
                long readStarted = Perf.Now;
                stored = await ListStore.LoadAsync(storeKey);
                Perf.Mark("Carga: lista guardada leída (" + (stored == null ? 0 : stored.Count) + " elementos)", readStarted);
                if (ticket != _loadTicket) return;
                if (stored != null && stored.Count == 0) stored = null;
            }

            if (stored != null)
            {
                long showStarted = Perf.Now;
                ShowEntries(stored);
                Perf.Mark("Carga: lista guardada mostrada", showStarted);
            }
            else
            {
                _items = new ObservableCollection<DriveEntry>();
                BindItems();
                SetLoading(true);
                UpdateCommandBar();
            }

            try
            {
                long fetchStarted = Perf.Now;
                List<DriveEntry> list = await FetchAsync(folderId);
                Perf.Mark("Carga: lista bajada de OneDrive (" + list.Count + " elementos)", fetchStarted);
                if (ticket != _loadTicket) return;

                long saveStarted = Perf.Now;
                if (storeKey != null && !_searchMode) await ListStore.SaveAsync(storeKey, list);
                Perf.Mark("Carga: lista guardada en el teléfono", saveStarted);
                if (ticket != _loadTicket) return;

                if (stored == null || ListStore.Signature(stored) != ListStore.Signature(list))
                {
                    long showStarted2 = Perf.Now;
                    if (stored != null && TryMergeEntries(list))
                    {
                        _cache[key] = _items.ToList();
                        Perf.Mark("Carga: lista actualizada en el lugar", showStarted2);
                    }
                    else
                    {
                        _cache[key] = list;
                        ShowEntries(list);
                        Perf.Mark("Carga: lista nueva mostrada", showStarted2);
                    }
                }
                else
                {
                    _cache[key] = _items.ToList();
                    Perf.Mark("Carga: sin cambios respecto a lo guardado");
                }
            }
            catch (GraphException ex)
            {
                if (ticket != _loadTicket) return;
                if (stored != null && ex.StatusCode != 401) return;   // se queda lo guardado

                if (ex.StatusCode == 401) ShowSignIn(ex.Message);
                else ShowMessage(ex.Message, Loc.T("Reintentar"), () => LoadFolderAsync(true));
            }
            catch (Exception ex)
            {
                if (ticket != _loadTicket) return;
                if (stored != null) return;
                ShowMessage(Loc.F("Error inesperado al cargar ({0}): {1}", ex.GetType().Name, ex.Message), Loc.T("Reintentar"), () => LoadFolderAsync(true));
            }
            finally
            {
                if (ticket == _loadTicket) SetLoading(false);
                Perf.Mark("Carga terminada: " + key, loadStarted);
            }
        }

        private static readonly string[] PhotoQueries = { "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "webp" };
        private static readonly string[] VideoQueries = { "mp4", "mov", "wmv", "avi", "m4v", "mkv", "3gp" };
        private static readonly string[] DocQueries = { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv" };

        private Task<List<DriveEntry>> FetchAsync(string folderId)
        {
            if (_section == Section.Photos) return Graph.FindFilesAsync(PhotoQueries, x => x.Kind == FileKind.Image);
            if (_section == Section.Videos) return Graph.FindFilesAsync(VideoQueries, x => x.Kind == FileKind.Video);
            if (_section == Section.Docs)
            {
                return Graph.FindFilesAsync(DocQueries, x =>
                    x.Kind == FileKind.Pdf || x.Kind == FileKind.Word || x.Kind == FileKind.Excel ||
                    x.Kind == FileKind.PowerPoint || x.Kind == FileKind.Text || x.Kind == FileKind.OneNote);
            }
            return Graph.ListChildrenAsync(folderId);
        }

        private string EmptyText()
        {
            return (_searchMode || _section != Section.All) ? Loc.T("No se encontró nada.") : Loc.T("Esta carpeta está vacía.");
        }

        private List<DriveEntry> CurrentList()
        {
            if (_searchMode) return _searchResults;

            List<DriveEntry> list;
            return _cache.TryGetValue(CurrentKey, out list) ? list : null;
        }

        // Si lo bajado tiene los mismos elementos y el mismo orden que lo mostrado, solo se actualizan sus datos
        // (no se reemplaza la lista: sin parpadeo y sin volver a cargar miniaturas)
        private bool TryMergeEntries(List<DriveEntry> fresh)
        {
            if (_searchMode || _items == null || _items.Count != fresh.Count) return false;

            var byId = new Dictionary<string, DriveEntry>();
            foreach (DriveEntry shown in _items) byId[shown.Id] = shown;

            foreach (DriveEntry f in fresh)
            {
                if (!byId.ContainsKey(f.Id)) return false;
            }

            List<DriveEntry> order = SortEntries(fresh);
            for (int i = 0; i < order.Count; i++)
            {
                if (_items[i].Id != order[i].Id) return false;
            }

            foreach (DriveEntry f in fresh) byId[f.Id].UpdateFrom(f);
            return true;
        }

        private void ShowEntries(List<DriveEntry> list)
        {
            ShowEntries(list, !_searchMode);
        }

        private void ShowEntries(List<DriveEntry> list, bool sort)
        {
            _items = new ObservableCollection<DriveEntry>(sort ? SortEntries(list) : list);
            BindItems();
            HideMessage();
            Motion.Refresh(_gridMode ? (UIElement)ItemsGrid : ItemsList);   // la lista nueva entra con un desvanecido suave

            if (_items.Count == 0)
            {
                ShowMessage(EmptyText(), null, null);
            }
            UpdateCommandBar();
        }

        private void UpdateEmptyState()
        {
            if (_items.Count == 0 && !_loadingNow && MessagePanel.Visibility == Visibility.Collapsed)
            {
                ShowMessage(EmptyText(), null, null);
            }
            UpdateCommandBar();
        }

        private List<DriveEntry> SortEntries(IEnumerable<DriveEntry> source)
        {
            string mode = AppSettings.SortMode;
            List<DriveEntry> all = source.ToList();
            IEnumerable<DriveEntry> folders = all.Where(x => x.IsFolder);
            IEnumerable<DriveEntry> files = all.Where(x => !x.IsFolder);

            IEnumerable<DriveEntry> sortedFolders;
            IEnumerable<DriveEntry> sortedFiles;
            switch (mode)
            {
                case "DateDesc":
                    sortedFolders = folders.OrderByDescending(x => x.Modified);
                    sortedFiles = files.OrderByDescending(x => x.Modified);
                    break;
                case "DateAsc":
                    sortedFolders = folders.OrderBy(x => x.Modified);
                    sortedFiles = files.OrderBy(x => x.Modified);
                    break;
                case "SizeDesc":
                    sortedFolders = folders.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase);
                    sortedFiles = files.OrderByDescending(x => x.Size);
                    break;
                case "SizeAsc":
                    sortedFolders = folders.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase);
                    sortedFiles = files.OrderBy(x => x.Size);
                    break;
                default:
                    sortedFolders = folders.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase);
                    sortedFiles = files.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase);
                    break;
            }
            return sortedFolders.Concat(sortedFiles).ToList();
        }

        private void RemoveDeleted()
        {
            foreach (List<DriveEntry> list in _cache.Values) list.RemoveAll(x => x.IsDeleted);
            if (_searchResults != null) _searchResults.RemoveAll(x => x.IsDeleted);

            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].IsDeleted) _items.RemoveAt(i);
            }
            UpdateEmptyState();
        }

        private async void Item_Click(object sender, ItemClickEventArgs e)
        {
            if (_suppressClick) return;   // el toque que abrió el menú contextual no abre el archivo

            DriveEntry entry = e.ClickedItem as DriveEntry;
            if (entry == null) return;

            await OpenEntryAsync(entry);
        }

        private async Task OpenEntryAsync(DriveEntry entry)
        {
            if (entry.IsFolder) await OpenFolderAsync(entry);
            else if (entry.IsMedia) OpenViewer(entry);
            else await OpenDocumentAsync(entry, false);
        }

        private async Task OpenFolderAsync(DriveEntry entry)
        {
            if (_searchMode)
            {
                // Desde una búsqueda se entra a la carpeta como si fuera una ruta nueva
                _searchMode = false;
                _searchResults = null;
                _path.Clear();
                SearchBox.Text = "";
                ApplySearchUi();
            }
            _section = Section.All;
            UpdateDrawerHighlight();

            _path.Add(new Crumb { Id = entry.Id, Name = entry.Name });
            UpdateHeader();
            await LoadFolderAsync(false);
        }

        private void OpenViewer(DriveEntry entry)
        {
            List<DriveEntry> media = _items.Where(x => x.IsMedia).ToList();
            int index = media.IndexOf(entry);
            if (index < 0) return;

            Frame.Navigate(typeof(ViewerPage), new ViewerArgs { Items = media, Index = index });
        }

        // Documentos: se baja una copia temporal y se abre con la app que corresponda (Excel, Word, PDF...)
        private async Task OpenDocumentAsync(DriveEntry entry, bool chooseApp)
        {
            CancellationTokenSource cts = BeginBusy(Loc.F("Descargando {0}…", entry.Name));
            if (cts == null)
            {
                await FileOps.MessageAsync(Loc.T("Hay otra operación en curso. Espera a que termine."));
                return;
            }

            StorageFile local = null;
            try
            {
                var progress = new Progress<double>(SetBusyProgress);
                local = await Graph.GetLocalCopyAsync(entry, progress, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo abrir"));
                return;
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo preparar el archivo. Revisa tu conexión y el espacio disponible."), Loc.T("No se pudo abrir"));
                return;
            }
            finally
            {
                EndBusy();
            }

            try
            {
                bool opened = false;
                PinLock.ExpectExternalApp();
                if (!chooseApp) opened = await Launcher.LaunchFileAsync(local);
                if (!opened)
                {
                    // Sin app predeterminada: que Windows deje elegir una
                    var options = new LauncherOptions { DisplayApplicationPicker = true };
                    PinLock.ExpectExternalApp();
                    opened = await Launcher.LaunchFileAsync(local, options);
                }
                if (!opened)
                {
                    await FileOps.MessageAsync(Loc.T("No hay ninguna aplicación instalada que pueda abrir este tipo de archivo. ") +
                                               Loc.T("Puedes descargarlo y abrirlo desde otra app."), Loc.T("No se pudo abrir"));
                }
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo abrir el archivo con otra aplicación."), Loc.T("No se pudo abrir"));
            }
        }

        private CancellationTokenSource BeginBusy(string text)
        {
            if (_busyCts != null) return null;

            _busyCts = new CancellationTokenSource();
            BusyText.Text = text;
            BusyBar.Value = 0;
            Motion.Show(BusyPanel);
            return _busyCts;
        }

        private void SetBusyText(string text)
        {
            BusyText.Text = text;
            BusyBar.Value = 0;
        }

        private void SetBusyProgress(double value)
        {
            BusyBar.Value = value;
        }

        private void EndBusy()
        {
            Motion.Hide(BusyPanel);
            if (_busyCts != null)
            {
                _busyCts.Dispose();
                _busyCts = null;
            }
        }

        private void BusyCancel_Click(object sender, RoutedEventArgs e)
        {
            if (_busyCts != null) _busyCts.Cancel();
        }

        private void ApplyViewMode()
        {
            if (_gridMode) { ItemsList.Visibility = Visibility.Collapsed; Motion.Show(ItemsGrid); }
            else { ItemsGrid.Visibility = Visibility.Collapsed; Motion.Show(ItemsList); }

            ViewButton.Label = _gridMode ? Loc.T("Lista") : Loc.T("Miniaturas");
            ViewButton.Icon = new FontIcon
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Glyph = _gridMode ? "" : ""
            };
        }

        private void ViewButton_Click(object sender, RoutedEventArgs e)
        {
            SetSelectionMode(false);
            _gridMode = !_gridMode;
            AppSettings.GridMode = _gridMode;
            ApplyViewMode();
        }

        private void SelectButton_Click(object sender, RoutedEventArgs e)
        {
            SetSelectionMode(true);
        }

        private void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            ListViewBase view = ActiveView;
            if (view.SelectedItems.Count >= _items.Count) view.SelectedItems.Clear();
            else view.SelectAll();
        }

        private void CancelSelectionButton_Click(object sender, RoutedEventArgs e)
        {
            SetSelectionMode(false);
        }

        private void Items_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_selectionMode) UpdateCommandBar();
        }

        private void SetSelectionMode(bool enabled)
        {
            _selectionMode = enabled;

            foreach (ListViewBase view in new ListViewBase[] { ItemsList, ItemsGrid })
            {
                if (enabled)
                {
                    view.IsItemClickEnabled = false;   // al tocar se marca en vez de abrir
                    view.SelectionMode = ListViewSelectionMode.Multiple;
                }
                else
                {
                    if (view.SelectedItems.Count > 0) view.SelectedItems.Clear();
                    view.SelectionMode = ListViewSelectionMode.None;
                    view.IsItemClickEnabled = true;
                }
            }

            UpdateCommandBar();
        }

        private List<DriveEntry> SelectedEntries()
        {
            return ActiveView.SelectedItems.Cast<DriveEntry>().ToList();
        }

        private void UpdateCommandBar()
        {
            bool signedIn = OneDriveAuth.IsSignedIn;
            Visibility normal = _selectionMode ? Visibility.Collapsed : Visibility.Visible;
            Visibility selecting = _selectionMode ? Visibility.Visible : Visibility.Collapsed;

            RefreshButton.Visibility = normal;
            SortButton.Visibility = normal;
            NewFolderButton.Visibility = normal;
            UploadButton.Visibility = normal;
            ViewButton.Visibility = normal;
            SelectButton.Visibility = normal;
            SearchButton.Visibility = normal;

            bool canModify = signedIn && !_searchMode && _section == Section.All;
            NewFolderButton.IsEnabled = canModify;
            UploadButton.IsEnabled = canModify;
            ViewButton.IsEnabled = signedIn;
            SelectButton.IsEnabled = signedIn && _items.Count > 0;
            SearchButton.IsEnabled = signedIn;

            DownloadSelectedButton.Visibility = selecting;
            ShareSelectedButton.Visibility = selecting;
            MoveSelectedButton.Visibility = selecting;
            RenameSelectedButton.Visibility = selecting;
            DeleteSelectedButton.Visibility = selecting;
            CancelSelectionButton.Visibility = selecting;
            SelectionCountText.Visibility = selecting;

            SelectAllButton.Visibility = (_selectionMode && _section == Section.All) ? Visibility.Visible : Visibility.Collapsed;
            SelectAllButton.Label = (_selectionMode && ActiveView.SelectedItems.Count >= _items.Count && _items.Count > 0)
                ? Loc.T("Quitar selección") : Loc.T("Seleccionar todo");

            int count = _selectionMode ? ActiveView.SelectedItems.Count : 0;
            SelectionCountText.Text = count == 0 ? Loc.T("Selecciona elementos") : (count == 1 ? Loc.T("1 seleccionado") : Loc.F("{0} seleccionados", count));

            DownloadSelectedButton.IsEnabled = count > 0;
            ShareSelectedButton.IsEnabled = count > 0;
            MoveSelectedButton.IsEnabled = count > 0;
            RenameSelectedButton.IsEnabled = count == 1;
            DeleteSelectedButton.IsEnabled = count > 0;

            RefreshButton.IsEnabled = signedIn;
            SortButton.IsEnabled = signedIn;
        }

        private void MenuButton_Click(object sender, RoutedEventArgs e)
        {
            AppDrawer.Toggle();
        }

        // Sección pedida desde el menú lateral (se aplica al volver a esta pantalla o ahora mismo si ya está abierta)
        public static string PendingSection;
        public static MainPage Instance { get; private set; }

        public void ApplyPendingSection()
        {
            string key = PendingSection;
            PendingSection = null;
            if (key == null) return;

            Section target = key == "photos" ? Section.Photos : key == "videos" ? Section.Videos : key == "docs" ? Section.Docs : Section.All;
            var ignored = GoToSectionAsync(target);
        }

        private void UpdateDrawerHighlight()
        {
            AppDrawer.Section = _section == Section.Photos ? "photos" : _section == Section.Videos ? "videos" : _section == Section.Docs ? "docs" : "all";
        }

        private async Task GoToSectionAsync(Section section)
        {
            if (!OneDriveAuth.IsSignedIn) return;

            if (_searchMode)
            {
                _searchMode = false;
                _searchResults = null;
                SearchBox.Text = "";
                ApplySearchUi();
            }

            _section = section;
            _path.Clear();
            UpdateDrawerHighlight();
            UpdateHeader();
            await LoadFolderAsync(false);
        }

        private async void NewFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if (!OneDriveAuth.IsSignedIn || _searchMode || _section != Section.All) return;

            string name = await FileOps.PromptNameAsync(Loc.T("Crear una nueva carpeta"), Loc.T("Nueva carpeta"), false);
            if (name == null) return;

            try
            {
                DriveEntry folder = await Graph.CreateFolderAsync(CurrentFolderId, name);
                List<DriveEntry> list = CurrentList();
                if (list != null)
                {
                    list.Add(folder);
                    ShowEntries(list);
                }
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo crear la carpeta"));
            }
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (_searchMode)
            {
                await RunSearchAsync(SearchBox.Text.Trim());
                return;
            }

            _cache.Remove(CurrentKey);
            await LoadFolderAsync(true);
        }

        private async void SortButton_Click(object sender, RoutedEventArgs e)
        {
            var options = new[]
            {
                new KeyValuePair<string, string>("Name", Loc.T("Nombre (A-Z)")),
                new KeyValuePair<string, string>("DateDesc", Loc.T("Fecha: más nueva primero")),
                new KeyValuePair<string, string>("DateAsc", Loc.T("Fecha: más antigua primero")),
                new KeyValuePair<string, string>("SizeDesc", Loc.T("Tamaño: mayor primero")),
                new KeyValuePair<string, string>("SizeAsc", Loc.T("Tamaño: menor primero"))
            };

            var dialog = new ContentDialog { Title = Loc.T("Ordenar por"), CloseButtonText = Loc.T("Cancelar") };
            var panel = new StackPanel();
            string current = AppSettings.SortMode;
            string chosen = null;

            foreach (var option in options)
            {
                var radio = new RadioButton
                {
                    Content = option.Value,
                    Tag = option.Key,
                    IsChecked = option.Key == current,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                radio.Checked += (s, a) =>
                {
                    chosen = (string)((RadioButton)s).Tag;
                    dialog.Hide();
                };
                panel.Children.Add(radio);
            }
            dialog.Content = panel;

            try { await dialog.ShowAsync(); }
            catch (Exception) { return; }

            if (chosen == null || chosen == current) return;

            AppSettings.SortMode = chosen;
            List<DriveEntry> list = CurrentList();
            if (list != null && !_searchMode) ShowEntries(list);
        }

        private void ApplySearchUi()
        {
            Motion.SetVisible(SearchBox, _searchMode);
            Motion.SetVisible(CloseSearchButton, _searchMode);
            UpdateHeader();
            UpdateCommandBar();
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            if (!OneDriveAuth.IsSignedIn) return;

            SetSelectionMode(false);
            _searchMode = true;
            ApplySearchUi();
            SearchBox.Focus(FocusState.Programmatic);
        }

        private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter) return;

            e.Handled = true;
            this.Focus(FocusState.Programmatic);   // cierra el teclado
            await RunSearchAsync(SearchBox.Text.Trim());
        }

        private async void CloseSearchButton_Click(object sender, RoutedEventArgs e)
        {
            await ExitSearchAsync();
        }

        private async Task ExitSearchAsync()
        {
            _searchMode = false;
            _searchResults = null;
            SearchBox.Text = "";
            ApplySearchUi();
            await LoadFolderAsync(false);
        }

        private async Task RunSearchAsync(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            SetSelectionMode(false);
            int ticket = ++_loadTicket;
            HideMessage();
            _items = new ObservableCollection<DriveEntry>();
            BindItems();
            SetLoading(true);

            try
            {
                List<DriveEntry> results = await Graph.SearchAsync(text);
                if (ticket != _loadTicket) return;

                _searchResults = results;
                ShowEntries(results, false);
            }
            catch (GraphException ex)
            {
                if (ticket != _loadTicket) return;

                if (ex.StatusCode == 401) ShowSignIn(ex.Message);
                else ShowMessage(ex.Message, Loc.T("Reintentar"), () => RunSearchAsync(text));
            }
            finally
            {
                if (ticket == _loadTicket) SetLoading(false);
            }
        }

        private async void UploadMedia_Click(object sender, RoutedEventArgs e)
        {
            await UploadAsync(true);
        }

        private async void UploadFiles_Click(object sender, RoutedEventArgs e)
        {
            await UploadAsync(false);
        }

        private async Task UploadAsync(bool media)
        {
            if (!OneDriveAuth.IsSignedIn || _searchMode || _section != Section.All) return;

            IReadOnlyList<StorageFile> files;
            try
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = media ? PickerViewMode.Thumbnail : PickerViewMode.List,
                    SuggestedStartLocation = media ? PickerLocationId.PicturesLibrary : PickerLocationId.Downloads
                };
                if (media)
                {
                    foreach (string extension in new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".mp4", ".wmv", ".mov", ".avi", ".m4v", ".mkv" })
                    {
                        picker.FileTypeFilter.Add(extension);
                    }
                }
                else
                {
                    picker.FileTypeFilter.Add("*");
                }
                PinLock.ExpectExternalApp();
                files = await picker.PickMultipleFilesAsync();
            }
            catch (Exception)
            {
                return;
            }
            if (files == null || files.Count == 0) return;

            CancellationTokenSource cts = BeginBusy(Loc.T("Subiendo…"));
            if (cts == null)
            {
                await FileOps.MessageAsync(Loc.T("Hay otra operación en curso. Espera a que termine."));
                return;
            }

            string key = CurrentKey;
            string folderId = CurrentFolderId;
            int uploaded = 0;
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    SetBusyText(files.Count == 1
                        ? Loc.F("Subiendo {0}…", files[i].Name)
                        : Loc.F("Subiendo {0} de {1}: {2}", i + 1, files.Count, files[i].Name));

                    await Graph.UploadAsync(folderId, files[i], new Progress<double>(SetBusyProgress), cts.Token);
                    uploaded++;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo subir"));
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo leer el archivo que se iba a subir."), Loc.T("No se pudo subir"));
            }
            finally
            {
                EndBusy();
            }

            if (uploaded > 0)
            {
                FileOps.ShowToast(Loc.T("Subida completada"), uploaded == 1 ? files[0].Name : Loc.F("{0} archivos subidos", uploaded));
                _cache.Remove(key);
                _cache.Remove(Section.Photos.ToString());
                _cache.Remove(Section.Videos.ToString());
                _cache.Remove(Section.Docs.ToString());
                if (key == CurrentKey && !_searchMode) await LoadFolderAsync(true);
            }
        }

        private async void DownloadSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            List<DriveEntry> files = SelectedEntries().Where(x => !x.IsFolder).ToList();
            if (files.Count == 0)
            {
                await FileOps.MessageAsync(Loc.T("Las carpetas todavía no se pueden descargar. Selecciona archivos."));
                return;
            }

            StorageFolder folder = await FileOps.PickFolderAsync();
            if (folder == null) return;

            CancellationTokenSource cts = BeginBusy(Loc.T("Descargando…"));
            if (cts == null)
            {
                await FileOps.MessageAsync(Loc.T("Hay otra operación en curso. Espera a que termine."));
                return;
            }

            try
            {
                int done = await FileOps.DownloadManyAsync(files, folder, SetBusyText, SetBusyProgress, cts.Token);
                FileOps.ShowToast(Loc.T("Descarga completada"), done == 1 ? files[0].Name : Loc.F("{0} archivos guardados en {1}", done, folder.Name));
                SetSelectionMode(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo descargar"));
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo guardar el archivo. Revisa el espacio disponible y la conexión."), Loc.T("No se pudo descargar"));
            }
            finally
            {
                EndBusy();
            }
        }

        private void ShareFiles_Click(object sender, RoutedEventArgs e)
        {
            StartShare(false);
        }

        private void ShareLink_Click(object sender, RoutedEventArgs e)
        {
            StartShare(true);
        }

        private void StartShare(bool links)
        {
            List<DriveEntry> selected = SelectedEntries();
            if (!links) selected = selected.Where(x => !x.IsFolder).ToList();

            if (selected.Count == 0)
            {
                var ignored = FileOps.MessageAsync(Loc.T("Las carpetas no se pueden enviar como archivo. Usa «Enviar vínculo»."));
                return;
            }

            if (links)
            {
                var ignoredLinks = ShareLinksAsync(selected);
                return;
            }

            _shareEntries = selected;
            _shareLinks = false;
            _shareUrls = null;
            PinLock.ExpectExternalApp();
            DataTransferManager.ShowShareUI();
        }

        // Primero se crean los vínculos y recién entonces se abre la lista de apps (así no se queda esperando la red)
        private async Task ShareLinksAsync(List<DriveEntry> entries)
        {
            try
            {
                var urls = new List<string>();
                foreach (DriveEntry entry in entries)
                {
                    urls.Add(await Graph.CreateLinkAsync(entry.Id));
                }

                _shareEntries = entries;
                _shareLinks = true;
                _shareUrls = urls;
                PinLock.ExpectExternalApp();
                DataTransferManager.ShowShareUI();
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("Compartir enlace"));
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo preparar lo que quieres compartir. Revisa tu conexión."), Loc.T("Compartir enlace"));
            }
        }

        private async void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            List<DriveEntry> entries = _shareEntries;
            if (entries == null || entries.Count == 0)
            {
                args.Request.FailWithDisplayText(Loc.T("No hay elementos seleccionados."));
                return;
            }

            if (_shareLinks && _shareUrls != null && _shareUrls.Count > 0)
            {
                FileOps.FillShareLinks(args, entries, _shareUrls);
                return;
            }

            DataRequestDeferral deferral = args.Request.GetDeferral();
            try
            {
                await FileOps.FillShareAsync(args, entries, _shareLinks);
            }
            catch (Exception)
            {
                args.Request.FailWithDisplayText(Loc.T("No se pudo preparar lo que quieres compartir. Revisa tu conexión."));
            }
            finally
            {
                deferral.Complete();
            }
        }

        private async void RenameSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            List<DriveEntry> selected = SelectedEntries();
            if (selected.Count != 1) return;

            await RenameEntryAsync(selected[0]);
        }

        private async Task RenameEntryAsync(DriveEntry entry)
        {
            string name = await FileOps.PromptNameAsync(Loc.T("Renombrar"), entry.Name, !entry.IsFolder);
            if (name == null || name == entry.Name) return;

            try
            {
                string finalName = await Graph.RenameAsync(entry.Id, name);
                entry.ApplyName(finalName);
                SetSelectionMode(false);

                List<DriveEntry> list = CurrentList();
                if (list != null) ShowEntries(list);
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo renombrar"));
            }
        }

        private async void MoveSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            await MoveEntriesAsync(SelectedEntries());
        }

        // Mover archivos o carpetas a otra carpeta de OneDrive
        private async Task MoveEntriesAsync(List<DriveEntry> selected)
        {
            if (selected.Count == 0) return;

            // Una carpeta no se puede mover dentro de sí misma: no se ofrece como destino
            var exclude = selected.Where(x => x.IsFolder).Select(x => x.Id).ToList();
            FileOps.FolderChoice destination = await FileOps.PickOneDriveFolderAsync(Loc.T("Mover a"), Loc.T("Mover aquí"), exclude);
            if (destination == null) return;

            int moved = 0, failed = 0;
            string lastError = null;
            try
            {
                string destinationId = destination.Id ?? await Graph.GetRootIdAsync();
                foreach (DriveEntry entry in selected)
                {
                    try
                    {
                        await Graph.MoveAsync(entry.Id, destinationId);
                        moved++;
                    }
                    catch (GraphException ex)
                    {
                        failed++;
                        lastError = ex.Message;
                    }
                }
            }
            catch (GraphException ex)
            {
                failed = selected.Count - moved;
                lastError = ex.Message;
            }

            SetSelectionMode(false);

            if (moved > 0)
            {
                // Lo movido cambia de lugar: se vuelve a leer lo que se está viendo
                _cache.Clear();
                if (_searchMode) await RunSearchAsync(SearchBox.Text.Trim());
                else await LoadFolderAsync(true);

                FileOps.ShowToast(Loc.T("Mover"), moved == 1 ? Loc.F("Movido a {0}", destination.Name) : Loc.F("{0} elementos movidos a {1}", moved, destination.Name));
            }

            if (failed > 0)
            {
                await FileOps.MessageAsync(Loc.F("No se pudieron mover {0} elemento(s).\n{1}", failed, lastError), Loc.T("Mover"));
            }
        }

        private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            await DeleteEntriesAsync(SelectedEntries());
        }

        private async Task DeleteEntriesAsync(List<DriveEntry> selected)
        {
            if (selected.Count == 0) return;

            string question = selected.Count == 1
                ? Loc.F("¿Eliminar «{0}»?", selected[0].Name)
                : Loc.F("¿Eliminar {0} elementos?", selected.Count);
            if (selected.Any(x => x.IsFolder)) question += "\n\n" + Loc.T("Las carpetas se eliminan con todo su contenido.");
            question += "\n\n" + Loc.T("Irán a la papelera de OneDrive.");

            if (!await FileOps.ConfirmAsync(question, Loc.T("Eliminar"), Loc.T("Eliminar"))) return;

            int failed = 0;
            string lastError = null;
            foreach (DriveEntry entry in selected)
            {
                try
                {
                    await Graph.DeleteAsync(entry.Id);
                    entry.IsDeleted = true;
                    _items.Remove(entry);
                    foreach (List<DriveEntry> cachedList in _cache.Values) cachedList.RemoveAll(x => x.Id == entry.Id);
                    if (_searchResults != null) _searchResults.RemoveAll(x => x.Id == entry.Id);
                }
                catch (GraphException ex)
                {
                    failed++;
                    lastError = ex.Message;
                }
            }

            SetSelectionMode(false);
            UpdateEmptyState();

            if (failed > 0)
            {
                await FileOps.MessageAsync(Loc.F("No se pudieron eliminar {0} elemento(s).\n{1}", failed, lastError), Loc.T("Eliminar"));
            }
        }

        private DispatcherTimer _holdTimer;
        private DriveEntry _holdEntry;
        private ListViewBase _holdView;
        private Windows.Foundation.Point _holdStart;
        private bool _suppressClick;

        private void HookHold(ListViewBase view)
        {
            view.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Hold_Pressed), true);
            view.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Hold_Moved), true);
            view.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Hold_Cancel), true);
            view.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Hold_Cancel), true);
            view.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(Hold_Cancel), true);
            view.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(Hold_Cancel), true);
        }

        private void Hold_Pressed(object sender, PointerRoutedEventArgs e)
        {
            CancelHold();
            if (_selectionMode || _loadingNow) return;

            var element = e.OriginalSource as FrameworkElement;
            DriveEntry entry = element != null ? element.DataContext as DriveEntry : null;
            if (entry == null) return;

            _holdView = (ListViewBase)sender;
            _holdEntry = entry;
            _holdStart = e.GetCurrentPoint(_holdView).Position;

            if (_holdTimer == null)
            {
                _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _holdTimer.Tick += HoldTimer_Tick;
            }
            _holdTimer.Start();
        }

        private void Hold_Moved(object sender, PointerRoutedEventArgs e)
        {
            if (_holdEntry == null || _holdView == null) return;

            Windows.Foundation.Point p = e.GetCurrentPoint(_holdView).Position;
            double dx = p.X - _holdStart.X, dy = p.Y - _holdStart.Y;
            if (dx * dx + dy * dy > 15 * 15) CancelHold();   // se está desplazando: no es una pulsación larga
        }

        private void Hold_Cancel(object sender, PointerRoutedEventArgs e)
        {
            CancelHold();
        }

        private void CancelHold()
        {
            if (_holdTimer != null) _holdTimer.Stop();
            _holdEntry = null;
        }

        private void HoldTimer_Tick(object sender, object e)
        {
            _holdTimer.Stop();
            DriveEntry entry = _holdEntry;
            ListViewBase view = _holdView;
            _holdEntry = null;
            if (entry == null || view == null) return;

            ShowContextMenu(entry, view, _holdStart);
        }

        private Task ShowInfoAsync(DriveEntry entry)
        {
            return FileOps.ShowInfoAsync(entry, (ControlTemplate)Resources["FolderIconTemplate"]);
        }

        private void ShowContextMenu(DriveEntry entry, ListViewBase view, Windows.Foundation.Point point)
        {
            _suppressClick = true;

            var flyout = new MenuFlyout();

            var open = new MenuFlyoutItem { Text = Loc.T("Abrir") };
            open.Click += async (s, a) => await OpenEntryAsync(entry);
            flyout.Items.Add(open);

            var move = new MenuFlyoutItem { Text = Loc.T("Mover") };
            move.Click += async (s, a) => await MoveEntriesAsync(new List<DriveEntry> { entry });
            flyout.Items.Add(move);

            // Las carpetas solo se pueden compartir como vínculo
            var shareFile = new MenuFlyoutItem { Text = Loc.T("Compartir archivo"), IsEnabled = !entry.IsFolder };
            shareFile.Click += (s, a) =>
            {
                _shareEntries = new List<DriveEntry> { entry };
                _shareLinks = false;
                _shareUrls = null;
                PinLock.ExpectExternalApp();
                DataTransferManager.ShowShareUI();
            };
            flyout.Items.Add(shareFile);

            var shareLink = new MenuFlyoutItem { Text = Loc.T("Compartir enlace") };
            shareLink.Click += (s, a) =>
            {
                var ignoredLink = ShareLinksAsync(new List<DriveEntry> { entry });
            };
            flyout.Items.Add(shareLink);

            var rename = new MenuFlyoutItem { Text = Loc.T("Renombrar") };
            rename.Click += async (s, a) => await RenameEntryAsync(entry);
            flyout.Items.Add(rename);

            var delete = new MenuFlyoutItem { Text = Loc.T("Eliminar") };
            delete.Click += async (s, a) => await DeleteEntriesAsync(new List<DriveEntry> { entry });
            flyout.Items.Add(delete);

            var info = new MenuFlyoutItem { Text = Loc.T("Información") };
            info.Click += async (s, a) => await ShowInfoAsync(entry);
            flyout.Items.Add(info);

            flyout.Closed += (s, a) => _suppressClick = false;
            flyout.ShowAt(view, point);
        }
    }
}
