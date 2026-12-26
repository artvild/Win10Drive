using System;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    // Contenedor de toda la app: la pantalla actual (Frame) con el menú lateral encima.
    // Así el menú ☰ se puede abrir desde cualquier pantalla.
    public sealed class AppShell : Grid
    {
        public Frame Frame { get; private set; }

        public AppShell(Frame frame)
        {
            Frame = frame;
            Children.Add(frame);
            Children.Add(new AppDrawer());
        }
    }

    // Menú lateral propio con animación de deslizamiento (sin SplitView: cerrado no deja ninguna capa tapando la pantalla)
    public sealed partial class AppDrawer : UserControl
    {
        private const double DrawerWidth = 280;
        private static AppDrawer _instance;

        // Sección que se está viendo en el explorador: "all", "photos", "videos" o "docs"
        public static string Section = "all";

        private bool _open;
        private Storyboard _board;
        private Action _after;
        private string _lang;
        private string _accountKey;

        public AppDrawer()
        {
            this.InitializeComponent();
            _instance = this;
            ApplyLanguage();
        }

        public static bool IsOpen
        {
            get { return _instance != null && _instance._open; }
        }

        public static void Toggle()
        {
            if (_instance == null) return;
            if (_instance._open) _instance.CloseThen(null);
            else _instance.OpenNow();
        }

        public static void Close()
        {
            if (_instance != null) _instance.CloseThen(null);
        }

        // Cierra al instante (sin animación): al cambiar de pantalla o al bloquear con PIN
        public static void CloseNow()
        {
            if (_instance != null && _instance._open) _instance.SetOpen(false, false);
        }

        // Para avisar que cambió la sesión o la sección: se vuelve a leer la próxima vez que se abra
        public static void Invalidate()
        {
            if (_instance != null) _instance._accountKey = null;
        }

        private void OpenNow()
        {
            Frame frame = App.CurrentFrame;
            // Con la pantalla de PIN (o al recibir archivos compartidos) el menú no se abre
            if (frame == null || frame.Content is PinPage || frame.Content is ShareTargetPage) return;

            if (_lang != Loc.Code) ApplyLanguage();
            RefreshAccount();
            Highlight();
            ReserveBar(frame);
            SetOpen(true, true);
        }

        // La barra de acciones de la pantalla (abajo) la dibuja Windows por encima de todo.
        // El menú se queda más corto por abajo, justo lo que mide la barra, para que la barra siga visible y sin tapar nada del menú
        private void ReserveBar(Frame frame)
        {
            double height = 0;
            try
            {
                Page page = frame.Content as Page;
                AppBar bar = page != null ? page.BottomAppBar : null;
                if (bar != null && bar.Visibility == Visibility.Visible) height = bar.ActualHeight;
            }
            catch (Exception) { }
            DrawerLayer.Margin = new Thickness(0, 0, 0, height);
        }

        private void ApplyLanguage()
        {
            _lang = Loc.Code;
            SetButton(AllFilesButton, null, "OneDrive");
            SetButton(PhotosButton, "a.jpg", Loc.T("Fotos"));
            SetButton(VideosButton, "a.mp4", Loc.T("Videos"));
            SetButton(DocsButton, "a.txt", Loc.T("Documentos"));
            SettingsLabel.Text = Loc.T("Configuración");
        }

        private void SetButton(Button button, string sampleFile, string text)
        {
            FrameworkElement icon;
            if (sampleFile == null)
            {
                icon = new ContentControl { Width = 30, Height = 30, Template = (ControlTemplate)Resources["FolderIconTemplate"], IsTabStop = false };
            }
            else
            {
                var sample = new DriveEntry { Name = sampleFile };
                sample.Classify();
                var tile = new Grid { Width = 30, Height = 30, Background = sample.IconBrush };
                tile.Children.Add(new Viewbox
                {
                    Width = 20, Height = 20,
                    Child = new Windows.UI.Xaml.Shapes.Path { Data = sample.IconGeometry, Fill = new SolidColorBrush(Windows.UI.Colors.White) }
                });
                icon = tile;
            }
            icon.Margin = new Thickness(0, 0, 14, 0);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            button.Content = row;
        }

        private static string CurrentAccountKey()
        {
            return OneDriveAuth.IsSignedIn ? "in:" + (OneDriveAuth.UserName ?? "") : "out";
        }

        private void RefreshAccount()
        {
            string key = CurrentAccountKey();
            if (key == _accountKey) return;
            _accountKey = key;

            string name = OneDriveAuth.UserName ?? "";
            UserNameText.Text = name;
            ProfileRow.Visibility = name.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ProfileInitial.Text = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "";
            ProfileInitial.Visibility = Visibility.Visible;
            ProfileCircle.Fill = (Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"];

            if (name.Length > 0 && OneDriveAuth.IsSignedIn)
            {
                var ignored = LoadProfilePhotoAsync();
            }
        }

        private async Task LoadProfilePhotoAsync()
        {
            try
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    BitmapImage photo = await ThumbnailStore.LoadProfileAsync(pass == 1);
                    if (photo == null || !OneDriveAuth.IsSignedIn) continue;

                    ProfileCircle.Fill = new ImageBrush { ImageSource = photo, Stretch = Stretch.UniformToFill };
                    ProfileInitial.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception) { }
        }

        private void Highlight()
        {
            try
            {
                Brush accent = (Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"];
                Action<Button, bool> paint = (button, selected) =>
                {
                    if (selected) button.Foreground = accent;
                    else button.ClearValue(Control.ForegroundProperty);
                };

                object page = App.CurrentFrame != null ? App.CurrentFrame.Content : null;
                bool inMain = page is MainPage;
                paint(AllFilesButton, inMain && Section == "all");
                paint(PhotosButton, inMain && Section == "photos");
                paint(VideosButton, inMain && Section == "videos");
                paint(DocsButton, inMain && Section == "docs");
                paint(SettingsButton, page is SettingsPage);
            }
            catch (Exception) { }
        }

        private void SetOpen(bool open, bool animate)
        {
            _open = open;

            if (_board != null)
            {
                try { _board.Stop(); } catch (Exception) { }
                _board = null;
            }

            double slideTo = open ? 0 : -DrawerWidth;
            double fadeTo = open ? 1 : 0;

            if (open) DrawerLayer.Visibility = Visibility.Visible;

            if (!animate || DrawerLayer.Visibility == Visibility.Collapsed && !open)
            {
                Finish(open, slideTo, fadeTo);
                return;
            }

            try
            {
                var duration = new Duration(TimeSpan.FromMilliseconds(open ? 240 : 170));
                var slide = new DoubleAnimation { To = slideTo, Duration = duration, EasingFunction = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn } };
                Storyboard.SetTarget(slide, DrawerSlide);
                Storyboard.SetTargetProperty(slide, "X");
                var fade = new DoubleAnimation { To = fadeTo, Duration = duration };
                Storyboard.SetTarget(fade, DrawerScrim);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var board = new Storyboard();
                board.Children.Add(slide);
                board.Children.Add(fade);
                board.Completed += (s, a) =>
                {
                    if (!ReferenceEquals(_board, board)) return;
                    try { board.Stop(); } catch (Exception) { }
                    _board = null;
                    Finish(open, slideTo, fadeTo);
                    RunAfter();
                };
                _board = board;
                board.Begin();

                // Seguro: si por algo la animación no avisa que terminó, se deja todo en su sitio igualmente
                var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
                guard.Tick += (s, a) =>
                {
                    guard.Stop();
                    if (ReferenceEquals(_board, board))
                    {
                        try { board.Stop(); } catch (Exception) { }
                        _board = null;
                        Finish(open, slideTo, fadeTo);
                        RunAfter();
                    }
                };
                guard.Start();
            }
            catch (Exception)
            {
                Finish(open, slideTo, fadeTo);
            }
        }

        private void Finish(bool open, double slideTo, double fadeTo)
        {
            DrawerSlide.X = slideTo;
            DrawerScrim.Opacity = fadeTo;
            DrawerLayer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DrawerScrim_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseThen(null);
        }

        // Lo que se hace tras elegir algo del menú se ejecuta cuando el menú ya terminó de cerrarse
        private void CloseThen(Action action)
        {
            _after = action;
            if (_open) SetOpen(false, true);
            else RunAfter();
        }

        private void RunAfter()
        {
            Action action = _after;
            _after = null;
            if (action == null) return;

            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => action());
        }

        private void AllFilesButton_Click(object sender, RoutedEventArgs e)
        {
            CloseThen(() => GoTo(typeof(MainPage), "all"));
        }

        private void PhotosButton_Click(object sender, RoutedEventArgs e)
        {
            CloseThen(() => GoTo(typeof(MainPage), "photos"));
        }

        private void VideosButton_Click(object sender, RoutedEventArgs e)
        {
            CloseThen(() => GoTo(typeof(MainPage), "videos"));
        }

        private void DocsButton_Click(object sender, RoutedEventArgs e)
        {
            CloseThen(() => GoTo(typeof(MainPage), "docs"));
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            CloseThen(() => GoTo(typeof(SettingsPage), null));
        }

        private static void GoTo(Type page, string section)
        {
            Frame frame = App.CurrentFrame;
            if (frame == null) return;

            if (page == typeof(MainPage)) MainPage.PendingSection = section;

            if (frame.Content != null && frame.Content.GetType() == page)
            {
                if (page == typeof(MainPage) && MainPage.Instance != null) MainPage.Instance.ApplyPendingSection();
                return;
            }

            bool inHistory = false;
            foreach (PageStackEntry entry in frame.BackStack)
            {
                if (entry.SourcePageType == page) inHistory = true;
            }

            if (inHistory)
            {
                while (frame.BackStack.Count > 0 && frame.BackStack[frame.BackStack.Count - 1].SourcePageType != page)
                {
                    frame.BackStack.RemoveAt(frame.BackStack.Count - 1);
                }
                frame.GoBack();
            }
            else
            {
                frame.Navigate(page);
            }
        }
    }
}
