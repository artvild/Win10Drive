using System;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.Background;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    // Pantallas que quieren atender el botón "atrás" antes que la navegación normal
    public interface IBackInterceptor
    {
        bool TryHandleBack();
    }

    sealed partial class App : Application
    {
        private DateTime _suspendedUtc = DateTime.MinValue;

        public static Frame CurrentFrame
        {
            get
            {
                object content = Window.Current.Content;
                var shell = content as AppShell;
                return shell != null ? shell.Frame : content as Frame;
            }
        }

        public App()
        {
            Perf.Mark("App: se crea");
            Loc.Init();
            ThemeManager.ApplyToApplication(this);
            this.InitializeComponent();

            // Al volver a la app después de un rato en segundo plano, se pide el PIN otra vez
            this.Suspending += (s, args) => { _suspendedUtc = DateTime.UtcNow; };
            this.Resuming += (s, args) =>
            {
                var autoSync = SyncEngine.AutoRunAsync(8);
                var frame = CurrentFrame;
                if (frame == null || !PinLock.IsEnabled) return;
                if (frame.Content is PinPage || frame.Content is ShareTargetPage) return;
                if (!PinLock.ShouldLockAfter(_suspendedUtc)) return;
                frame.Navigate(typeof(PinPage), "resume");
            };

            this.UnhandledException += async (s, args) =>
            {
                args.Handled = true;
                string detail = args.Exception == null ? args.Message : args.Exception.GetType().FullName + ": " + args.Exception.Message + "\n\n" + args.Exception.StackTrace;
                await FileOps.MessageAsync(detail, Loc.T("Error en Win10Drive"));
            };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Perf.Mark("App: OnLaunched");
            Frame rootFrame = CurrentFrame;

            if (rootFrame == null)
            {
                rootFrame = new Frame();
                rootFrame.RequestedTheme = ThemeManager.Element;
                rootFrame.ContentTransitions = new TransitionCollection
                {
                    new NavigationThemeTransition { DefaultNavigationTransitionInfo = new DrillInNavigationTransitionInfo() }
                };
                rootFrame.NavigationFailed += OnNavigationFailed;
                // El menú lateral (☰) vive encima de la pantalla actual, así se abre desde cualquier lugar
                var shell = new AppShell(rootFrame);
                shell.RequestedTheme = ThemeManager.Element;
                Window.Current.Content = shell;

                // Se registra una sola vez: si la app se reactiva desde el mosaico no se duplica
                SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
                rootFrame.Navigated += (s, args) =>
                {
                    AppDrawer.CloseNow();
                    SystemNavigationManager.GetForCurrentView().AppViewBackButtonVisibility =
                        rootFrame.CanGoBack ? AppViewBackButtonVisibility.Visible : AppViewBackButtonVisibility.Collapsed;
                };

                var ignored = Maintenance.RunAsync();

                // El token se prepara desde ya, mientras se arma la pantalla (así no se espera después)
                var warm = System.Threading.Tasks.Task.Run(() => OneDriveAuth.GetAccessTokenAsync());   // en segundo plano: la bóveda de claves es lenta y congelaba la pantalla

                // Sincronización de carpetas (si el usuario la activó): empieza un poco después de abrir la app
                var autoSync = SyncEngine.AutoRunAsync(20);
                var bgReg = SyncBackground.UpdateRegistrationAsync();
            }

            if (rootFrame.Content == null)
            {
                if (PinLock.IsEnabled)
                {
                    PinLock.LaunchArguments = e.Arguments;
                    rootFrame.Navigate(typeof(PinPage), "launch", new SuppressNavigationTransitionInfo());
                }
                else
                {
                    rootFrame.Navigate(typeof(MainPage), e.Arguments, new SuppressNavigationTransitionInfo());
                }
            }

            Window.Current.Activate();
            Perf.StartUiMonitor();
            Perf.Mark("App: ventana activada");
        }

        // Windows despierta la app cada cierto tiempo para sincronizar sin abrirla
        protected override async void OnBackgroundActivated(BackgroundActivatedEventArgs args)
        {
            base.OnBackgroundActivated(args);
            if (args.TaskInstance.Task.Name != SyncBackground.TaskName) return;

            BackgroundTaskDeferral deferral = args.TaskInstance.GetDeferral();
            args.TaskInstance.Canceled += (sender, reason) => SyncEngine.Cancel();
            try { await SyncEngine.RunBackgroundAsync(); }
            catch (System.Exception) { }
            finally { deferral.Complete(); }
        }

        // Win10Drive aparece en la lista de "Compartir" de otras apps: aquí llegan los archivos que se comparten
        protected override void OnShareTargetActivated(ShareTargetActivatedEventArgs args)
        {
            var frame = new Frame();
            frame.RequestedTheme = ThemeManager.Element;
            frame.NavigationFailed += OnNavigationFailed;
            Window.Current.Content = frame;
            frame.Navigate(typeof(ShareTargetPage), args.ShareOperation);
            Window.Current.Activate();
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (AppDrawer.IsOpen)
            {
                AppDrawer.Close();
                e.Handled = true;
                return;
            }

            Frame rootFrame = CurrentFrame;

            // La pantalla actual puede querer atender "atrás" primero (cerrar menú, salir de la selección, subir de carpeta...)
            var interceptor = rootFrame?.Content as IBackInterceptor;
            if (interceptor != null && interceptor.TryHandleBack())
            {
                e.Handled = true;
                return;
            }

            if (rootFrame != null && rootFrame.CanGoBack)
            {
                e.Handled = true;
                rootFrame.GoBack();
            }
        }

        private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }
    }
}
