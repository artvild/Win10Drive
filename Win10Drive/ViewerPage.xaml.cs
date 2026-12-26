using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;
using Windows.Networking.Connectivity;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    public class ViewerArgs
    {
        public List<DriveEntry> Items { get; set; }
        public int Index { get; set; }
    }

    public sealed partial class ViewerPage : Page, IBackInterceptor
    {
        private readonly HashSet<string> _originalLoading = new HashSet<string>();

        private ObservableCollection<DriveEntry> _items;
        private DriveEntry _playing;
        private bool _barsVisible = true;
        private bool _shareLinks;
        private DataTransferManager _dataTransferManager;
        private CancellationTokenSource _busyCts;

        public ViewerPage()
        {
            this.InitializeComponent();
            ShareFileItem.Text = Loc.T("Enviar archivo");
            ShareLinkItem.Text = Loc.T("Enviar vínculo");
            RotateLabel.Text = Loc.T("Girar");
            DownloadLabel.Text = Loc.T("Descargar");
            ShareLabel.Text = Loc.T("Compartir");
            DeleteLabel.Text = Loc.T("Eliminar");
            RenameItem.Text = Loc.T("Renombrar");
            MoveItem.Text = Loc.T("Mover");
            InfoItem.Text = Loc.T("Información");
            BusyCancelButton.Content = Loc.T("Cancelar");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _dataTransferManager = DataTransferManager.GetForCurrentView();
            _dataTransferManager.DataRequested += OnDataRequested;

            var args = e.Parameter as ViewerArgs;
            if (args == null || args.Items == null || args.Items.Count == 0) return;

            _items = new ObservableCollection<DriveEntry>(args.Items);
            Flip.ItemsSource = _items;
            Flip.SelectedIndex = Math.Max(0, Math.Min(args.Index, _items.Count - 1));
            ShowCurrent();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);

            if (_dataTransferManager != null)
            {
                _dataTransferManager.DataRequested -= OnDataRequested;
            }

            StopVideo();
            if (_busyCts != null) _busyCts.Cancel();

            // Las fotos grandes no se quedan en memoria al salir
            if (_items != null)
            {
                foreach (DriveEntry entry in _items) ReleasePreview(entry);
            }
        }

        // "Atrás" primero detiene el video
        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            AppDrawer.Toggle();
        }

        public bool TryHandleBack()
        {
            if (_playing != null || Player.Visibility == Visibility.Visible)
            {
                StopVideo();
                return true;
            }
            return false;
        }

        private DriveEntry Current()
        {
            if (_items == null) return null;
            int index = Flip.SelectedIndex;
            return (index >= 0 && index < _items.Count) ? _items[index] : null;
        }

        private void Flip_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            StopVideo();
            ShowCurrent();
        }

        private void ShowCurrent()
        {
            if (_items == null) return;
            int index = Flip.SelectedIndex;
            if (index < 0 || index >= _items.Count) return;

            DriveEntry entry = _items[index];
            TitleText.Text = entry.Name;
            DateText.Text = entry.Modified.LocalDateTime.ToString("d MMM yyyy", Loc.Culture);

            var ignored = LoadPreviewAsync(entry, true);
            for (int i = 0; i < _items.Count; i++)
            {
                int distance = Math.Abs(i - index);
                // En equipos de poca memoria las vecinas solo cargan la vista previa (el original solo la foto que se está viendo)
                if (distance == 1) { var ignoredNeighbor = LoadPreviewAsync(_items[i], !MemoryProfile.IsLow); }
                else if (distance > 1) ReleasePreview(_items[i]);
            }
        }

        private static void ReleasePreview(DriveEntry entry)
        {
            if (entry.PreviewState != 0)
            {
                entry.PreviewState = 0;
                entry.Preview = null;
            }
        }

        private static bool IsMeteredConnection()
        {
            try
            {
                ConnectionProfile profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null) return true;
                return profile.GetConnectionCost().NetworkCostType != NetworkCostType.Unrestricted;   // datos móviles = medido
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Primero una vista previa liviana; con Wi-Fi después el original (para poder ampliar con detalle)
        private async Task LoadPreviewAsync(DriveEntry entry, bool original)
        {
            // Una vecina que solo tenía la vista previa y ahora es la actual: se le carga el original
            if (entry.PreviewState == 2 && original)
            {
                await LoadOriginalAsync(entry);
                return;
            }

            if (entry.PreviewState != 0) return;
            entry.PreviewState = 1;

            try
            {
                BitmapImage quick = ThumbnailCache.Get(entry.Id);
                if (quick != null) entry.Preview = quick;

                long previewStarted = Perf.Now;
                BitmapImage preview = await Graph.GetBitmapAsync(entry.Id, "large", MemoryProfile.PreviewWidth);
                Perf.Mark("Visor: vista previa de " + entry.Name, previewStarted);
                if (entry.PreviewState == 0) return;   // se soltó mientras cargaba

                if (preview != null)
                {
                    entry.Preview = preview;
                }
                else if (entry.Preview == null)
                {
                    // Si no hay vista grande, se usa la miniatura de OneDrive
                    BitmapImage small = await ThumbnailStore.LoadAsync(entry.Id);
                    if (entry.PreviewState == 0) return;
                    if (small != null) entry.Preview = small;
                }
                entry.PreviewState = 2;
            }
            catch (Exception)
            {
                if (entry.PreviewState == 1) entry.PreviewState = 2;
                return;
            }

            // La que se está viendo ahora también carga el original aunque se haya pedido como vecina
            if (original || entry == Current()) await LoadOriginalAsync(entry);
        }

        // 3) Original: con Wi-Fi siempre; con datos móviles solo si es pequeño (hasta 3 MB) o no hay otra imagen
        private async Task LoadOriginalAsync(DriveEntry entry)
        {
            if (entry.PreviewState != 2 || entry.Kind != FileKind.Image) return;
            if (entry.Size > MemoryProfile.MaxOriginalBytes || MemoryProfile.UnderPressure) return;
            if (IsMeteredConnection() && entry.Preview != null && entry.Size > 3000000) return;
            if (!_originalLoading.Add(entry.Id)) return;

            try
            {
                long originalStarted = Perf.Now;
                byte[] bytes = await Graph.GetContentBytesAsync(entry.Id);
                Perf.Mark("Visor: original descargado de " + entry.Name + " (" + (bytes == null ? 0 : bytes.Length / 1024) + " KB)", originalStarted);
                if (entry.PreviewState == 0 || bytes == null || bytes.Length == 0) return;

                long decodeStarted = Perf.Now;
                BitmapImage full = await ThumbnailStore.DecodeOrientedAsync(bytes, MemoryProfile.OriginalWidth);
                Perf.Mark("Visor: original decodificado", decodeStarted);
                bytes = null;
                if (entry.PreviewState == 0) return;

                entry.Preview = full;
                entry.PreviewState = 3;
            }
            catch (Exception) { }
            finally
            {
                _originalLoading.Remove(entry.Id);
            }
        }

        private void Flip_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _barsVisible = !_barsVisible;
            ApplyBars();
        }

        private void Player_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _barsVisible = !_barsVisible;
            ApplyBars();
            RestartHideTimer();
        }

        // Durante la reproducción, los controles (incluida la pausa del centro) se ocultan solos a los 3 segundos; al tocar vuelven
        private DispatcherTimer _hideTimer;

        private void RestartHideTimer()
        {
            if (_hideTimer == null)
            {
                _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _hideTimer.Tick += (s, a) =>
                {
                    _hideTimer.Stop();
                    if (_playing != null && Player.CurrentState == MediaElementState.Playing && !_draggingSlider)
                    {
                        _barsVisible = false;
                        ApplyBars();
                    }
                };
            }

            _hideTimer.Stop();
            if (_playing != null && _barsVisible && Player.CurrentState == MediaElementState.Playing) _hideTimer.Start();
        }

        // Con el video en pantalla, deslizar el dedo hacia los lados pasa al video o foto anterior / siguiente
        private void Player_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (_items == null || _items.Count < 2) return;

            double dx = e.Cumulative.Translation.X;
            double dy = e.Cumulative.Translation.Y;
            if (Math.Abs(dx) < Math.Abs(dy) * 1.2) return;

            bool fast = Math.Abs(e.Velocities.Linear.X) > 0.4;
            if (Math.Abs(dx) < (fast ? 30 : 90)) return;

            int index = Flip.SelectedIndex + (dx < 0 ? 1 : -1);
            index = Math.Max(0, Math.Min(_items.Count - 1, index));
            if (index != Flip.SelectedIndex) Flip.SelectedIndex = index;   // al cambiar, el video actual se detiene solo
        }

        private void ApplyBars()
        {
            Motion.SetVisible(TopBar, _barsVisible);
            Motion.SetVisible(BottomBar, _barsVisible);
            Motion.SetVisible(VideoControls, _barsVisible && _playing != null);
        }

        private DispatcherTimer _clock;
        private bool _updatingSlider;

        private static string FormatTime(TimeSpan time)
        {
            if (time < TimeSpan.Zero) time = TimeSpan.Zero;
            return time.TotalHours >= 1
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)time.TotalHours, time.Minutes, time.Seconds)
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", time.Minutes, time.Seconds);
        }

        private void StartClock()
        {
            if (_clock == null)
            {
                _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _clock.Tick += (s, a) => UpdateTimeline();
            }
            _clock.Start();
        }

        private void UpdateTimeline()
        {
            try
            {
                double total = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
                _updatingSlider = true;
                TimeSlider.Maximum = total > 0 ? total : 1;
                if (!_draggingSlider) TimeSlider.Value = Math.Min(Player.Position.TotalSeconds, TimeSlider.Maximum);
                _updatingSlider = false;

                ElapsedText.Text = FormatTime(Player.Position);
                TotalText.Text = FormatTime(Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : TimeSpan.Zero);
            }
            catch (Exception)
            {
                _updatingSlider = false;
            }
        }

        private bool _draggingSlider;

        private void TimeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_updatingSlider || _playing == null) return;

            RestartHideTimer();
            _draggingSlider = true;
            try { Player.Position = TimeSpan.FromSeconds(e.NewValue); }
            catch (Exception) { }
            ElapsedText.Text = FormatTime(TimeSpan.FromSeconds(e.NewValue));
            _draggingSlider = false;
        }

        private void PlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (_playing == null) return;
            if (Player.CurrentState == MediaElementState.Playing) Player.Pause();
            else Player.Play();
        }

        private void Player_MediaEnded(object sender, RoutedEventArgs e)
        {
            try
            {
                Player.Pause();
                Player.Position = TimeSpan.Zero;
            }
            catch (Exception) { }
            UpdateTimeline();
        }

        private async void PlayVideo_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;

            var element = sender as FrameworkElement;
            DriveEntry entry = element != null ? element.DataContext as DriveEntry : null;
            if (entry == null) return;

            await PlayAsync(entry);
        }

        private void SetVideoRing(bool active)
        {
            VideoRing.IsActive = active;
            VideoRing.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task PlayAsync(DriveEntry entry)
        {
            SetVideoRing(true);
            try
            {
                string url = await Graph.GetDownloadUrlAsync(entry.Id);
                if (string.IsNullOrEmpty(url)) throw new GraphException(0);

                // Si mientras tanto se deslizó a otro archivo, no se reproduce
                if (!ReferenceEquals(Flip.SelectedItem, entry))
                {
                    SetVideoRing(false);
                    return;
                }

                _playing = entry;
                _barsVisible = true;
                ApplyBars();
                StartClock();
                Player.Visibility = Visibility.Visible;
                Player.Source = new Uri(url);
                Player.Play();
            }
            catch (GraphException ex)
            {
                SetVideoRing(false);
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo reproducir"));
            }
            catch (Exception)
            {
                SetVideoRing(false);
                await FileOps.MessageAsync(Loc.T("No se pudo reproducir el video."), Loc.T("No se pudo reproducir"));
            }
        }

        private void StopVideo()
        {
            try
            {
                Player.Stop();
                Player.Source = null;
            }
            catch (Exception) { }

            if (_clock != null) _clock.Stop();
            if (_hideTimer != null) _hideTimer.Stop();
            Player.Visibility = Visibility.Collapsed;
            SetVideoRing(false);
            _playing = null;
            ApplyPlayerRotation();   // sin video: el reproductor vuelve a su posición normal
            ApplyBars();
        }

        private void Player_MediaOpened(object sender, RoutedEventArgs e)
        {
            SetVideoRing(false);
            ApplyPlayerRotation();   // ya se conoce el tamaño del video: se aplica el giro elegido
            if (_playing != null)
            {
                try { Player.Play(); } catch (Exception) { }   // arranca solo, sin tener que tocar play otra vez
            }
        }

        private static CompositeTransform TransformOf(Grid host)
        {
            var layer = host.Children.Count > 0 ? host.Children[0] as Grid : null;
            return layer == null ? null : layer.RenderTransform as CompositeTransform;
        }

        // Cuartos de vuelta (0 a 3, hacia la derecha) de cada archivo mientras se está en el visor
        private readonly Dictionary<DriveEntry, int> _quarterTurns = new Dictionary<DriveEntry, int>();

        private int TurnsOf(DriveEntry entry)
        {
            int turns;
            return entry != null && _quarterTurns.TryGetValue(entry, out turns) ? turns : 0;
        }

        private void RotateButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry == null) return;

            _quarterTurns[entry] = (TurnsOf(entry) + 1) % 4;

            var item = Flip.ContainerFromItem(entry) as DependencyObject;
            Image image = item == null ? null : FindImage(item);
            if (image != null) ApplyImageRotation(image);
            if (ReferenceEquals(_playing, entry)) ApplyPlayerRotation();
            if (_hideTimer != null && _playing != null && Player.CurrentState == MediaElementState.Playing) _hideTimer.Start();
        }

        private static Image FindImage(DependencyObject parent)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                var image = child as Image;
                if (image != null) return image;
                image = FindImage(child);
                if (image != null) return image;
            }
            return null;
        }

        // Al girar de lado, la foto se achica lo justo para que siga cabiendo completa en la pantalla
        private static double FitScale(double hostWidth, double hostHeight, double width, double height, int turns)
        {
            if (turns % 2 == 0 || width <= 0 || height <= 0 || hostWidth <= 0 || hostHeight <= 0) return 1;
            return Math.Min(hostWidth / height, hostHeight / width);
        }

        private void ApplyImageRotation(Image image)
        {
            var t = image.RenderTransform as CompositeTransform;
            if (t == null) return;

            int turns = TurnsOf(image.DataContext as DriveEntry);
            double scale = FitScale(Flip.ActualWidth, Flip.ActualHeight, image.ActualWidth, image.ActualHeight, turns);
            t.Rotation = turns * 90;
            t.ScaleX = scale;
            t.ScaleY = scale;
        }

        private void PreviewImage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var image = sender as Image;
            if (image != null) ApplyImageRotation(image);
        }

        private void PreviewImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            var image = sender as Image;
            if (image != null) ApplyImageRotation(image);
        }

        private void ApplyPlayerRotation()
        {
            var t = Player.RenderTransform as CompositeTransform;
            if (t == null) return;

            int turns = _playing == null ? 0 : TurnsOf(_playing);
            double scale = 1;
            if (turns % 2 == 1)
            {
                double w = Player.NaturalVideoWidth, h = Player.NaturalVideoHeight;
                double hostW = Flip.ActualWidth, hostH = Flip.ActualHeight;
                if (w > 0 && h > 0 && hostW > 0 && hostH > 0)
                {
                    double fit = Math.Min(hostW / w, hostH / h);   // tamaño con el que el video se ve ahora
                    scale = FitScale(hostW, hostH, w * fit, h * fit, turns);
                }
            }
            t.Rotation = turns * 90;
            t.ScaleX = scale;
            t.ScaleY = scale;
        }

        private void Player_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ApplyPlayerRotation();
        }

        // El deslizamiento para cambiar de archivo se mide sobre la pantalla, no sobre el video girado
        private void Player_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            var parent = Player.Parent as UIElement;
            if (parent != null) e.Container = parent;
        }

        private void Zoom_Delta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            var host = sender as Grid;
            CompositeTransform t = host == null ? null : TransformOf(host);
            if (t == null) return;

            double scale = Math.Max(1.0, Math.Min(5.0, t.ScaleX * e.Delta.Scale));
            t.ScaleX = scale;
            t.ScaleY = scale;

            if (scale > 1.01)
            {
                // Con zoom también se puede arrastrar la foto, sin salirse demasiado de la pantalla
                double maxX = (scale - 1) * host.ActualWidth / 2;
                double maxY = (scale - 1) * host.ActualHeight / 2;
                t.TranslateX = Math.Max(-maxX, Math.Min(maxX, t.TranslateX + e.Delta.Translation.X));
                t.TranslateY = Math.Max(-maxY, Math.Min(maxY, t.TranslateY + e.Delta.Translation.Y));
                host.ManipulationMode = ManipulationModes.Scale | ManipulationModes.TranslateX | ManipulationModes.TranslateY;
            }
            else
            {
                // Sin zoom: la foto vuelve al centro y el dedo vuelve a servir para pasar a la siguiente
                t.TranslateX = 0;
                t.TranslateY = 0;
                host.ManipulationMode = ManipulationModes.Scale | ManipulationModes.TranslateX;
            }
            e.Handled = true;
        }

        // Sin zoom, deslizar el dedo hacia los lados pasa a la foto o video anterior / siguiente
        private void Zoom_Completed(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            var host = sender as Grid;
            CompositeTransform t = host == null ? null : TransformOf(host);
            if (t == null || t.ScaleX > 1.01 || _items == null || _items.Count < 2) return;
            if (Math.Abs(e.Cumulative.Scale - 1.0) > 0.05) return;   // fue un pellizco, no un deslizamiento

            double dx = e.Cumulative.Translation.X;
            double dy = e.Cumulative.Translation.Y;
            if (Math.Abs(dx) < Math.Abs(dy) * 1.2) return;           // más vertical que horizontal

            bool fast = Math.Abs(e.Velocities.Linear.X) > 0.4;
            if (Math.Abs(dx) < (fast ? 30 : 90)) return;

            int index = Flip.SelectedIndex + (dx < 0 ? 1 : -1);
            index = Math.Max(0, Math.Min(_items.Count - 1, index));
            if (index != Flip.SelectedIndex) Flip.SelectedIndex = index;
        }

        private void Zoom_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            var host = sender as Grid;
            CompositeTransform t = host == null ? null : TransformOf(host);
            if (t == null) return;

            bool zoomed = t.ScaleX > 1.01;
            t.ScaleX = t.ScaleY = zoomed ? 1.0 : 2.5;
            t.TranslateX = 0;
            t.TranslateY = 0;
            host.ManipulationMode = zoomed ? (ManipulationModes.Scale | ManipulationModes.TranslateX)
                : ManipulationModes.Scale | ManipulationModes.TranslateX | ManipulationModes.TranslateY;
            e.Handled = true;
        }

        private void Player_CurrentStateChanged(object sender, RoutedEventArgs e)
        {
            switch (Player.CurrentState)
            {
                case MediaElementState.Opening:
                case MediaElementState.Buffering:
                    if (_playing != null) SetVideoRing(true);
                    break;
                default:
                    SetVideoRing(false);
                    break;
            }

            PlayPauseIcon.Glyph = Player.CurrentState == MediaElementState.Playing ? "\uE769" : "\uE768";

            if (Player.CurrentState == MediaElementState.Playing)
            {
                RestartHideTimer();
            }
            else if (Player.CurrentState == MediaElementState.Paused && _playing != null)
            {
                // En pausa los controles se quedan a la vista para poder seguir
                if (_hideTimer != null) _hideTimer.Stop();
                _barsVisible = true;
                ApplyBars();
            }
        }

        private async void Player_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            DriveEntry entry = _playing;
            if (entry == null) return;

            StopVideo();
            bool open = await FileOps.ConfirmAsync(
                Loc.T("No se pudo reproducir el video aquí. Puede que el teléfono no admita su formato.\n\n¿Quieres descargarlo y abrirlo con otra aplicación?"),
                Loc.T("Video"), Loc.T("Abrir con otra app"));
            if (!open) return;

            CancellationTokenSource cts = BeginBusy(Loc.F("Descargando {0}…", entry.Name));
            if (cts == null) return;

            StorageFile local = null;
            try
            {
                local = await Graph.GetLocalCopyAsync(entry, new Progress<double>(v => BusyBar.Value = v), cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                await FileOps.MessageAsync(Loc.T("No se pudo descargar el video. Revisa tu conexión y el espacio disponible."));
                return;
            }
            finally
            {
                EndBusy();
            }

            if (!await FileOps.LaunchAsync(local))
            {
                await FileOps.MessageAsync(Loc.T("No hay ninguna aplicación instalada que pueda abrir este video."));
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

        private async void DownloadButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry == null) return;

            StorageFolder folder = await FileOps.PickFolderAsync();
            if (folder == null) return;

            CancellationTokenSource cts = BeginBusy(Loc.F("Descargando {0}…", entry.Name));
            if (cts == null) return;

            try
            {
                await FileOps.DownloadManyAsync(new List<DriveEntry> { entry }, folder,
                    text => BusyText.Text = text, value => BusyBar.Value = value, cts.Token);
                FileOps.ShowToast(Loc.T("Descarga completada"), entry.Name);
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

        private void ShareFile_Click(object sender, RoutedEventArgs e)
        {
            _shareLinks = false;
            PinLock.ExpectExternalApp();
            DataTransferManager.ShowShareUI();
        }

        private void ShareLink_Click(object sender, RoutedEventArgs e)
        {
            _shareLinks = true;
            PinLock.ExpectExternalApp();
            DataTransferManager.ShowShareUI();
        }

        private async void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            DriveEntry entry = Current();
            if (entry == null)
            {
                args.Request.FailWithDisplayText(Loc.T("No hay ningún archivo para compartir."));
                return;
            }

            DataRequestDeferral deferral = args.Request.GetDeferral();
            try
            {
                await FileOps.FillShareAsync(args, new List<DriveEntry> { entry }, _shareLinks);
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

        private async void InfoButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry != null) await FileOps.ShowInfoAsync(entry, null);
        }

        private async void RenameButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry == null) return;

            string name = await FileOps.PromptNameAsync(Loc.T("Renombrar"), entry.Name, !entry.IsFolder);
            if (name == null || name == entry.Name) return;

            try
            {
                string finalName = await Graph.RenameAsync(entry.Id, name);
                entry.ApplyName(finalName);
                TitleText.Text = entry.Name;
                FileOps.ListChanged = true;
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo renombrar"));
            }
        }

        private async void MoveButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry == null) return;

            FileOps.FolderChoice destination = await FileOps.PickOneDriveFolderAsync(Loc.T("Mover a"), Loc.T("Mover aquí"), new List<string>());
            if (destination == null) return;

            try
            {
                string destinationId = destination.Id ?? await Graph.GetRootIdAsync();
                await Graph.MoveAsync(entry.Id, destinationId);
                FileOps.ListChanged = true;
                FileOps.ShowToast(Loc.T("Mover"), Loc.F("Movido a {0}", destination.Name));
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("Mover"));
            }
        }

        private async void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            DriveEntry entry = Current();
            if (entry == null) return;

            bool confirmed = await FileOps.ConfirmAsync(Loc.F("¿Eliminar «{0}»?\n\nIrá a la papelera de OneDrive.", entry.Name), Loc.T("Eliminar"), Loc.T("Eliminar"));
            if (!confirmed) return;

            try
            {
                StopVideo();
                await Graph.DeleteAsync(entry.Id);

                entry.IsDeleted = true;   // la lista principal lo quita al volver
                ReleasePreview(entry);
                _items.Remove(entry);

                if (_items.Count == 0 && Frame.CanGoBack)
                {
                    Frame.GoBack();
                }
            }
            catch (GraphException ex)
            {
                await FileOps.MessageAsync(ex.Message, Loc.T("No se pudo eliminar"));
            }
        }
    }
}
