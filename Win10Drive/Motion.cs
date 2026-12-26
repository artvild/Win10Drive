using System;
using System.Collections.Generic;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media.Animation;

namespace Win10Drive
{
    // Animaciones suaves de toda la app en un solo lugar: aparecer y desaparecer con un desvanecido corto
    // (en vez de saltar de golpe). Para cambiar la sensación de toda la app basta con tocar estos números.
    public static class Motion
    {
        public const int Short = 140;     // desaparecer
        public const int Medium = 200;    // aparecer

        private static readonly Dictionary<UIElement, Storyboard> Running = new Dictionary<UIElement, Storyboard>();

        public static void Show(UIElement element, int milliseconds = Medium)
        {
            if (element == null) return;
            bool visible = element.Visibility == Visibility.Visible;
            if (visible && element.Opacity >= 1 && !Running.ContainsKey(element)) return;

            double start = visible ? element.Opacity : 0;
            Stop(element);
            element.Opacity = start;
            element.Visibility = Visibility.Visible;
            Run(element, start, 1, milliseconds, null);
        }

        public static void Hide(UIElement element, int milliseconds = Short)
        {
            if (element == null || element.Visibility == Visibility.Collapsed) return;

            double start = element.Opacity;
            Stop(element);
            if (start <= 0.01)
            {
                element.Visibility = Visibility.Collapsed;
                element.Opacity = 1;
                return;
            }
            Run(element, start, 0, milliseconds, () =>
            {
                element.Visibility = Visibility.Collapsed;
                element.Opacity = 1;
            });
        }

        public static void SetVisible(UIElement element, bool visible)
        {
            if (visible) Show(element);
            else Hide(element);
        }

        // Cuando el contenido de una lista se reemplaza por completo (otra carpeta, otro orden): entra suavemente
        public static void Refresh(UIElement element)
        {
            if (element == null || element.Visibility != Visibility.Visible) return;
            Stop(element);
            element.Opacity = 0.6;
            Run(element, 0.6, 1, Medium, null);
        }

        private static void Stop(UIElement element)
        {
            Storyboard board;
            if (Running.TryGetValue(element, out board))
            {
                Running.Remove(element);
                try { board.Stop(); } catch (Exception) { }
            }
        }

        private static void Run(UIElement element, double from, double to, int milliseconds, Action done)
        {
            try
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
                    EasingFunction = new QuadraticEase { EasingMode = to > from ? EasingMode.EaseOut : EasingMode.EaseIn }
                };
                Storyboard.SetTarget(animation, element);
                Storyboard.SetTargetProperty(animation, "Opacity");

                var board = new Storyboard();
                board.Children.Add(animation);
                board.Completed += (s, a) =>
                {
                    Storyboard current;
                    if (!Running.TryGetValue(element, out current) || !ReferenceEquals(current, board)) return;
                    Running.Remove(element);
                    try { board.Stop(); } catch (Exception) { }
                    element.Opacity = to;
                    if (done != null) done();
                };
                Running[element] = board;
                board.Begin();
            }
            catch (Exception)
            {
                Running.Remove(element);
                element.Opacity = to;
                if (done != null) done();
            }
        }
    }
}
