using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;
using Windows.UI.Xaml.Shapes;

namespace Win10Drive
{
    public sealed partial class PinPage : Page, IBackInterceptor
    {
        private string _mode = "launch";     // "launch" = app recién abierta, "resume" = se vuelve a una pantalla ya abierta
        private string _entered = "";
        private Button _backspace;
        private bool _busy;                                   // mientras se comprueba o se desbloquea no se aceptan más teclas
        private readonly List<Ellipse> _dots = new List<Ellipse>();

        public PinPage()
        {
            this.InitializeComponent();
            TitleText.Text = Loc.T("Escribe tu PIN");
            BuildKeypad();
            BuildDots();
            UpdateDots();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _mode = (e.Parameter as string) ?? "launch";

            if (PinLock.BiometricEnabled) { var ignored = TryBiometricAsync(true); }
        }

        // Windows Hello: se ofrece solo si está activado y el teléfono lo tiene disponible
        private bool _biometricRunning;

        private async Task TryBiometricAsync(bool automatic)
        {
            if (_biometricRunning || _busy || !PinLock.BiometricEnabled) return;
            _biometricRunning = true;
            try
            {
                if (!await PinLock.IsBiometricAvailableAsync())
                {
                    BiometricButton.Visibility = Visibility.Collapsed;
                    return;
                }

                BiometricButton.Content = Loc.T("Usar Windows Hello");
                BiometricButton.Visibility = Visibility.Visible;

                if (automatic) await Task.Delay(350);   // deja que se vea la pantalla antes de pedirlo

                bool ok = await PinLock.VerifyBiometricAsync(Loc.T("Desbloquea Win10Drive"));
                if (ok && !_busy)
                {
                    _busy = true;
                    await UnlockSmoothlyAsync();
                }
            }
            finally
            {
                _biometricRunning = false;
            }
        }

        private async void BiometricButton_Click(object sender, RoutedEventArgs e)
        {
            await TryBiometricAsync(false);
        }

        private void BuildKeypad()
        {
            for (int c = 0; c < 3; c++) Keypad.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int r = 0; r < 4; r++) Keypad.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int i = 1; i <= 10; i++)
            {
                string digit = i == 10 ? "0" : i.ToString();
                int row = i == 10 ? 3 : (i - 1) / 3;
                int column = i == 10 ? 1 : (i - 1) % 3;
                Button button = MakeButton(digit);
                button.Click += (s, a) => AddDigit(digit);
                Grid.SetRow(button, row);
                Grid.SetColumn(button, column);
                Keypad.Children.Add(button);
            }

            _backspace = MakeButton("\uE750");
            _backspace.FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets");
            _backspace.Click += (s, a) =>
            {
                if (_busy) return;
                if (_entered.Length > 0) _entered = _entered.Substring(0, _entered.Length - 1);
                MessageText.Text = "";
                UpdateDots();
            };
            Grid.SetRow(_backspace, 3);
            Grid.SetColumn(_backspace, 2);
            Keypad.Children.Add(_backspace);
        }

        private static Button MakeButton(string text)
        {
            return new Button
            {
                Content = text,
                Width = 76,
                Height = 76,
                Margin = new Thickness(6),
                FontSize = 26,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private void BuildDots()
        {
            DotsPanel.Children.Clear();
            _dots.Clear();
            for (int i = 0; i < PinLock.Length; i++)
            {
                var dot = new Ellipse
                {
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(9, 0, 9, 0),
                    StrokeThickness = 2,
                    Stroke = this.Foreground,
                    Fill = new SolidColorBrush(Colors.Transparent),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 }
                };
                _dots.Add(dot);
                DotsPanel.Children.Add(dot);
            }
        }

        private void UpdateDots()
        {
            for (int i = 0; i < _dots.Count; i++)
            {
                _dots[i].Fill = i < _entered.Length ? this.Foreground : new SolidColorBrush(Colors.Transparent);
            }
        }

        private static void Pop(Ellipse dot)
        {
            var scale = (ScaleTransform)dot.RenderTransform;
            var storyboard = new Storyboard();
            foreach (string axis in new[] { "ScaleX", "ScaleY" })
            {
                var animation = new DoubleAnimation
                {
                    From = 0.55,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new BackEase { Amplitude = 0.7, EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(animation, scale);
                Storyboard.SetTargetProperty(animation, axis);
                storyboard.Children.Add(animation);
            }
            storyboard.Begin();
        }

        private void Shake()
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            double[] offsets = { 0, -14, 14, -10, 10, -5, 5, 0 };
            for (int i = 0; i < offsets.Length; i++)
            {
                animation.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(i * 50), Value = offsets[i] });
            }
            var storyboard = new Storyboard();
            Storyboard.SetTarget(animation, DotsShift);
            Storyboard.SetTargetProperty(animation, "X");
            storyboard.Children.Add(animation);
            storyboard.Begin();
        }

        private async void AddDigit(string digit)
        {
            if (_busy || _entered.Length >= PinLock.Length) return;

            MessageText.Text = "";
            _entered += digit;
            UpdateDots();
            Pop(_dots[_entered.Length - 1]);

            if (_entered.Length == PinLock.Length)
            {
                // Se deja ver el último círculo lleno antes de comprobar
                _busy = true;
                await Task.Delay(200);
                await CheckPinAsync();
            }
        }

        private async Task CheckPinAsync()
        {
            int wait = PinLock.WaitSeconds;
            if (wait > 0)
            {
                await FailAsync(Loc.F("Demasiados intentos. Espera {0} segundos.", wait));
                return;
            }

            if (PinLock.Verify(_entered))
            {
                await UnlockSmoothlyAsync();
                return;
            }

            wait = PinLock.WaitSeconds;
            await FailAsync(wait > 0 ? Loc.F("Demasiados intentos. Espera {0} segundos.", wait) : Loc.T("PIN incorrecto"));
        }

        private async Task FailAsync(string message)
        {
            MessageText.Text = message;
            Shake();
            await Task.Delay(420);

            _entered = "";
            UpdateDots();
            _busy = false;
        }

        private async Task UnlockSmoothlyAsync()
        {
            try
            {
                Brush accent = (Brush)Application.Current.Resources["SystemControlHighlightAccentBrush"];
                foreach (Ellipse dot in _dots)
                {
                    dot.Fill = accent;
                    dot.Stroke = accent;
                }

                await Task.Delay(180);

                var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(260), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
                Storyboard.SetTarget(fade, RootGrid);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Begin();
                await Task.Delay(270);
            }
            catch (Exception) { }

            Unlock();
        }

        private void Unlock()
        {
            Frame frame = this.Frame;
            if (frame == null) return;

            if (_mode == "resume" && frame.CanGoBack)
            {
                frame.GoBack(new SuppressNavigationTransitionInfo());
                return;
            }

            frame.Navigate(typeof(MainPage), PinLock.LaunchArguments, new SuppressNavigationTransitionInfo());
            frame.BackStack.Clear();
        }

        // Al volver a una pantalla ya abierta, "atrás" no sirve para saltarse el PIN; al abrir la app se puede salir
        public bool TryHandleBack()
        {
            return _mode == "resume";
        }
    }
}
