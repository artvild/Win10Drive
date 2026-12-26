using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Popups;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Win10Drive
{
    // Tareas de mantenimiento al abrir la app
    public static class Maintenance
    {
        public static async Task RunAsync()
        {
            // Se espera un poco para no competir con la carga de las miniaturas al abrir la app
            await Task.Delay(20000);
            long started = Perf.Now;
            await ThumbnailStore.TrimAsync();
            await Graph.CleanTempAsync();
            Perf.Mark("Mantenimiento terminado", started);
        }
    }

    // Ayudas compartidas por las pantallas: avisos, nombres, carpetas y compartir
    public static class FileOps
    {
        // Pruebas internas: muestra los tiempos medidos, con opción de copiarlos o borrarlos
        public static async Task ShowPerfAsync()
        {
            var text = new TextBlock
            {
                Text = Perf.Report(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };

            var dialog = new ContentDialog
            {
                Title = Loc.T("Tiempos de la app"),
                Content = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                PrimaryButtonText = Loc.T("Copiar"),
                SecondaryButtonText = Loc.T("Borrar"),
                CloseButtonText = Loc.T("Cerrar"),
                RequestedTheme = ThemeManager.Element,
                FullSizeDesired = true
            };

            dialog.PrimaryButtonClick += (s, a) =>
            {
                a.Cancel = true;   // se queda abierta
                var package = new DataPackage();
                package.SetText(text.Text);
                Clipboard.SetContent(package);
            };
            dialog.SecondaryButtonClick += (s, a) =>
            {
                a.Cancel = true;
                Perf.Reset();
                text.Text = Perf.Report();
            };

            try { await dialog.ShowAsync(); }
            catch (Exception) { }
        }

        // Se pone en true cuando el visor renombra o mueve algo: la lista principal se vuelve a leer al volver
        public static bool ListChanged;

        // Ventana de información, parecida a la del explorador de Windows 10 Mobile
        private static string JStr(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.String) return v.GetString();
            return null;
        }

        private static double? JNum(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.Number) return v.GetNumber();
            return null;
        }

        private static JsonObject JObj(JsonObject o, string key)
        {
            IJsonValue v;
            if (o != null && o.TryGetValue(key, out v) && v.ValueType == JsonValueType.Object) return v.GetObject();
            return null;
        }

        private static string InfoDuration(double milliseconds)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(milliseconds);
            return t.TotalHours >= 1
                ? ((int)t.TotalHours).ToString() + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                : t.Minutes.ToString() + ":" + t.Seconds.ToString("00");
        }

        private static string InfoDate(string iso)
        {
            DateTimeOffset when;
            if (string.IsNullOrEmpty(iso) || !DateTimeOffset.TryParse(iso, out when)) return null;
            return when.LocalDateTime.ToString("d/M/yyyy HH:mm", Loc.Culture);
        }

        private static async Task LoadInfoThumbAsync(DriveEntry entry, Image target)
        {
            try
            {
                BitmapImage bitmap = entry.Thumbnail ?? await Graph.GetBitmapAsync(entry.Id, "medium", 320);
                if (bitmap != null) target.Source = bitmap;
            }
            catch (Exception) { }
        }

        public static async Task ShowInfoAsync(DriveEntry entry, ControlTemplate folderTemplate)
        {
            // Datos extra (fotos, videos, audio) que la lista no trae
            JsonObject item = null;
            if (!entry.IsFolder)
            {
                try { item = await Graph.GetJsonAsync("https://graph.microsoft.com/v1.0/me/drive/items/" + entry.Id); }
                catch (Exception) { }
            }

            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };

            Action<string> section = sectionName =>
            {
                panel.Children.Add(new TextBlock { Text = sectionName, FontSize = 19, Margin = new Thickness(0, 12, 0, 0) });
                panel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Windows.UI.Colors.Gray), Opacity = 0.6, Margin = new Thickness(0, 2, 0, 2) });
            };

            Action<string, string> row = (label, value) =>
            {
                if (string.IsNullOrEmpty(value)) return;
                var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7, GridUnitType.Star) });
                var left = new TextBlock { Text = label, FontSize = 14, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };
                var right = new TextBlock { Text = value, FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                Grid.SetColumn(right, 1);
                grid.Children.Add(left);
                grid.Children.Add(right);
                panel.Children.Add(grid);
            };

            // Cabecera: miniatura o icono + nombre
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            FrameworkElement picture;
            if (entry.Kind == FileKind.Image || entry.Kind == FileKind.Video)
            {
                var image = new Image { Stretch = Stretch.UniformToFill };
                picture = new Grid { Width = 80, Height = 80, Background = entry.IconBrush, Children = { image } };
                var ignored = LoadInfoThumbAsync(entry, image);
            }
            else if (entry.IsFolder)
            {
                picture = new ContentControl { Width = 80, Height = 80, Template = folderTemplate, IsTabStop = false };
            }
            else
            {
                var tile = new Grid { Width = 80, Height = 80, Background = entry.IconBrush };
                tile.Children.Add(new TextBlock
                {
                    Text = entry.KindLabel, Visibility = entry.LabelVisibility, Foreground = new SolidColorBrush(Windows.UI.Colors.White),
                    FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
                tile.Children.Add(new Viewbox
                {
                    Width = 52, Height = 52, Visibility = entry.IconGlyphVisibility,
                    Child = new Windows.UI.Xaml.Shapes.Path { Data = entry.IconGeometry, Fill = new SolidColorBrush(Windows.UI.Colors.White) }
                });
                picture = tile;
            }

            var title = new TextBlock { Text = entry.Name, FontSize = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(title, 1);
            header.Children.Add(picture);
            header.Children.Add(title);
            panel.Children.Add(header);
            panel.Children.Add(new Border { Height = 6 });

            // Datos generales
            if (entry.Modified > DateTimeOffset.MinValue) row(Loc.T("Fecha de modificación:"), entry.Modified.LocalDateTime.ToString("d/M/yyyy", Loc.Culture));

            string extension = System.IO.Path.GetExtension(entry.Name ?? "").TrimStart('.').ToUpperInvariant();
            if (entry.IsFolder) row(Loc.T("Tipo de archivo:"), Loc.T("Carpeta"));
            else row(Loc.T("Tipo de archivo:"), extension.Length > 0 ? Loc.F("Archivo {0}", extension) : Loc.T("Archivo"));

            if (entry.IsFolder)
            {
                row(Loc.T("Contenido:"), entry.ChildCount == 1 ? Loc.T("1 elemento") : Loc.F("{0} elementos", entry.ChildCount));
            }
            row(Loc.T("Tamaño de archivo:"), DriveEntry.FormatSize(entry.Size) + " (" + entry.Size.ToString("N0", Loc.Culture) + " bytes)");

            // Origen
            JsonObject photo = JObj(item, "photo");
            JsonObject image2 = JObj(item, "image");
            JsonObject video = JObj(item, "video");
            JsonObject audio = JObj(item, "audio");
            JsonObject location = JObj(item, "location");
            JsonObject parent = JObj(item, "parentReference");

            string taken = InfoDate(JStr(photo, "takenDateTime"));
            string make = JStr(photo, "cameraMake");
            string model = JStr(photo, "cameraModel");
            string camera = ((make ?? "") + " " + (model ?? "")).Trim();
            string created = InfoDate(JStr(item, "createdDateTime"));

            string path = JStr(parent, "path");
            if (path != null)
            {
                int cut = path.IndexOf("root:", StringComparison.Ordinal);
                path = cut >= 0 ? path.Substring(cut + 5) : path;
                path = Uri.UnescapeDataString(path);
                path = path.Length == 0 ? "OneDrive" : "OneDrive" + path;
            }

            string coordinates = null;
            double? lat = JNum(location, "latitude"), lon = JNum(location, "longitude");
            if (lat.HasValue && lon.HasValue) coordinates = lat.Value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + ", " + lon.Value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);

            if (taken != null || camera.Length > 0 || created != null || path != null || coordinates != null)
            {
                section(Loc.T("Origen"));
                row(Loc.T("Fecha de captura"), taken);
                row(Loc.T("Cámara"), camera.Length > 0 ? camera : null);
                row(Loc.T("Fecha de creación"), created);
                row(Loc.T("Ubicación"), path);
                row(Loc.T("Coordenadas"), coordinates);
            }

            // Imagen
            double? width = JNum(image2, "width"), height = JNum(image2, "height");
            if (width.HasValue && height.HasValue && width.Value > 0)
            {
                section(Loc.T("Imagen"));
                row(Loc.T("Dimensiones"), (int)width.Value + " x " + (int)height.Value);
                row(Loc.T("Ancho"), Loc.F("{0} píxeles", (int)width.Value));
                row(Loc.T("Alto"), Loc.F("{0} píxeles", (int)height.Value));

                double? fNumber = JNum(photo, "fNumber"), focal = JNum(photo, "focalLength"), iso = JNum(photo, "iso");
                double? expNum = JNum(photo, "exposureNumerator"), expDen = JNum(photo, "exposureDenominator");
                if (fNumber.HasValue) row(Loc.T("Apertura"), "f/" + fNumber.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
                if (expNum.HasValue && expDen.HasValue && expDen.Value > 0) row(Loc.T("Exposición"), (int)expNum.Value + "/" + (int)expDen.Value + " s");
                if (iso.HasValue) row("ISO", ((int)iso.Value).ToString());
                if (focal.HasValue) row(Loc.T("Distancia focal"), focal.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " mm");
            }

            // Video
            if (video != null)
            {
                section(Loc.T("Video"));
                double? vw = JNum(video, "width"), vh = JNum(video, "height"), duration = JNum(video, "duration"), bitrate = JNum(video, "bitrate"), fps = JNum(video, "frameRate");
                if (vw.HasValue && vh.HasValue && vw.Value > 0) row(Loc.T("Dimensiones"), (int)vw.Value + " x " + (int)vh.Value);
                if (duration.HasValue) row(Loc.T("Duración"), InfoDuration(duration.Value));
                if (fps.HasValue && fps.Value > 0) row(Loc.T("Fotogramas por segundo"), fps.Value.ToString("0.##", Loc.Culture));
                if (bitrate.HasValue && bitrate.Value > 0) row(Loc.T("Velocidad de bits"), (bitrate.Value / 1000).ToString("N0", Loc.Culture) + " kbps");
            }

            // Audio
            if (audio != null)
            {
                section(Loc.T("Audio"));
                row(Loc.T("Título"), JStr(audio, "title"));
                row(Loc.T("Artista"), JStr(audio, "artist"));
                row(Loc.T("Álbum"), JStr(audio, "album"));
                double? length = JNum(audio, "duration"), kbps = JNum(audio, "bitrate");
                if (length.HasValue) row(Loc.T("Duración"), InfoDuration(length.Value));
                if (kbps.HasValue && kbps.Value > 0) row(Loc.T("Velocidad de bits"), ((int)kbps.Value).ToString() + " kbps");
            }

            var dialog = new ContentDialog
            {
                Title = Loc.T("Información"),
                Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                CloseButtonText = Loc.T("Cerrar"),
                RequestedTheme = ThemeManager.Element,
                FullSizeDesired = true
            };

            try { await dialog.ShowAsync(); }
            catch (Exception) { }
        }

        private static readonly char[] InvalidNameChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

        public static bool IsValidName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string trimmed = name.Trim();
            if (trimmed.IndexOfAny(InvalidNameChars) >= 0) return false;
            if (trimmed.EndsWith(".")) return false;
            return true;
        }

        public static async Task MessageAsync(string text, string title = null)
        {
            try
            {
                var dialog = title == null ? new MessageDialog(text) : new MessageDialog(text, title);
                // El botón se traduce con el idioma de la app (el del sistema saldría en otro idioma)
                dialog.Commands.Add(new UICommand(Loc.T("Cerrar")));
                dialog.DefaultCommandIndex = 0;
                dialog.CancelCommandIndex = 0;
                await dialog.ShowAsync();
            }
            catch (Exception) { }
        }

        // Pregunta con dos botones; devuelve true si se elige el primero
        public static async Task<bool> ConfirmAsync(string question, string title, string confirmText)
        {
            try
            {
                var dialog = new MessageDialog(question, title);
                dialog.Commands.Add(new UICommand(confirmText, null, "yes"));
                dialog.Commands.Add(new UICommand(Loc.T("Cancelar"), null, "no"));
                dialog.DefaultCommandIndex = 1;
                dialog.CancelCommandIndex = 1;

                IUICommand choice = await dialog.ShowAsync();
                return choice != null && "yes".Equals(choice.Id);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Pide un nombre (carpeta nueva o renombrar). Devuelve null si se cancela.
        public static async Task<string> PromptNameAsync(string title, string initial, bool selectNameOnly)
        {
            var box = new TextBox { Text = initial ?? "", MaxLength = 200 };
            var error = new TextBlock
            {
                Foreground = new SolidColorBrush(Colors.OrangeRed),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var panel = new StackPanel();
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

            dialog.Opened += (s, a) =>
            {
                box.Focus(FocusState.Programmatic);
                string text = box.Text;
                int length = text.Length;
                if (selectNameOnly)
                {
                    int dot = text.LastIndexOf('.');
                    if (dot > 0) length = dot;   // se selecciona el nombre y no la extensión
                }
                box.Select(0, length);
            };

            dialog.PrimaryButtonClick += (s, a) =>
            {
                if (!IsValidName(box.Text))
                {
                    a.Cancel = true;
                    error.Text = Loc.T("El nombre no puede estar vacío, terminar en punto ni contener \\ / : * ? \" < > |");
                    error.Visibility = Visibility.Visible;
                }
            };

            try
            {
                ContentDialogResult result = await dialog.ShowAsync();
                return result == ContentDialogResult.Primary ? box.Text.Trim() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Resultado del selector de carpetas de OneDrive (Id null = raíz)
        public sealed class FolderChoice
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }

        private sealed class PickerRow
        {
            public string Id;
            public string Name;
            public bool IsUp;
        }

        private static StackPanel MakePickerRow(PickerRow row, string glyph)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Height = 48, Tag = row, Background = new SolidColorBrush(Colors.Transparent) };
            panel.Children.Add(new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph, FontSize = 20, Margin = new Thickness(4, 0, 14, 0) });
            panel.Children.Add(new TextBlock { Text = row.Name, FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240 });
            return panel;
        }

        // Ventana para elegir una carpeta de OneDrive (para mover archivos). Devuelve null si se cancela.
        public static async Task<FolderChoice> PickOneDriveFolderAsync(string title, string primaryText, ICollection<string> excludeIds)
        {
            var path = new List<KeyValuePair<string, string>>();   // id, nombre

            var pathText = new TextBlock { FontSize = 14, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            var message = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            var ring = new ProgressRing { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
            var list = new ListView { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None };

            // Pantalla completa: la lista ocupa todo el alto disponible y se desplaza dentro
            double fullHeight = Math.Max(240, Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().VisibleBounds.Height - 160);
            var panel = new Grid { Height = fullHeight };
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(list, 1);
            Grid.SetRow(ring, 1);
            Grid.SetRow(message, 1);
            ring.VerticalAlignment = VerticalAlignment.Top;
            ring.Margin = new Thickness(0, 24, 0, 0);
            message.VerticalAlignment = VerticalAlignment.Top;
            panel.Children.Add(pathText);
            panel.Children.Add(list);
            panel.Children.Add(ring);
            panel.Children.Add(message);

            var dialog = new ContentDialog
            {
                Title = title,
                Content = panel,
                PrimaryButtonText = primaryText,
                SecondaryButtonText = Loc.T("Cancelar"),
                IsPrimaryButtonEnabled = false,
                RequestedTheme = ThemeManager.Element,
                FullSizeDesired = true
            };

            int ticket = 0;
            Func<Task> load = async () =>
            {
                int mine = ++ticket;
                list.Items.Clear();
                message.Visibility = Visibility.Collapsed;
                ring.IsActive = true;
                ring.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = false;
                pathText.Text = string.Join(" › ", new[] { "OneDrive" }.Concat(path.Select(p => p.Value)));

                try
                {
                    string folderId = path.Count == 0 ? null : path[path.Count - 1].Key;
                    List<DriveEntry> entries = await Graph.ListChildrenAsync(folderId);
                    if (mine != ticket) return;

                    if (path.Count > 0)
                    {
                        list.Items.Add(MakePickerRow(new PickerRow { Name = Loc.T("Carpeta anterior"), IsUp = true }, "\uE72B"));
                    }

                    int folders = 0;
                    foreach (DriveEntry entry in entries.Where(x => x.IsFolder && (excludeIds == null || !excludeIds.Contains(x.Id)))
                                                        .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                    {
                        list.Items.Add(MakePickerRow(new PickerRow { Id = entry.Id, Name = entry.Name }, "\uE8B7"));
                        folders++;
                    }

                    if (folders == 0)
                    {
                        message.Text = Loc.T("No hay carpetas aquí.");
                        message.Visibility = Visibility.Visible;
                    }
                    dialog.IsPrimaryButtonEnabled = true;
                }
                catch (GraphException ex)
                {
                    if (mine != ticket) return;
                    message.Text = ex.Message;
                    message.Visibility = Visibility.Visible;
                }
                catch (Exception)
                {
                    if (mine != ticket) return;
                    message.Text = Loc.T("No se pudo conectar con OneDrive. Revisa tu conexión.");
                    message.Visibility = Visibility.Visible;
                }
                finally
                {
                    if (mine == ticket)
                    {
                        ring.IsActive = false;
                        ring.Visibility = Visibility.Collapsed;
                    }
                }
            };

            list.ItemClick += async (s, a) =>
            {
                var row = a.ClickedItem as FrameworkElement;
                var item = row == null ? null : row.Tag as PickerRow;
                if (item == null) return;

                if (item.IsUp) path.RemoveAt(path.Count - 1);
                else path.Add(new KeyValuePair<string, string>(item.Id, item.Name));
                await load();
            };

            dialog.Opened += async (s, a) => await load();

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return null;

            return new FolderChoice
            {
                Id = path.Count == 0 ? null : path[path.Count - 1].Key,
                Name = path.Count == 0 ? "OneDrive" : path[path.Count - 1].Value
            };
        }

        // Selector de carpeta del teléfono (o de la tarjeta SD) donde guardar descargas
        public static async Task<StorageFolder> PickFolderAsync()
        {
            try
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    ViewMode = PickerViewMode.List
                };
                picker.FileTypeFilter.Add("*");
                PinLock.ExpectExternalApp();
                return await picker.PickSingleFolderAsync();
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Descarga varios archivos a una carpeta. Devuelve cuántos se guardaron.
        public static async Task<int> DownloadManyAsync(IList<DriveEntry> files, StorageFolder folder,
            Action<string> status, Action<double> progress, CancellationToken ct)
        {
            int done = 0;
            for (int i = 0; i < files.Count; i++)
            {
                DriveEntry entry = files[i];
                if (status != null)
                {
                    status(files.Count == 1
                        ? Loc.F("Descargando {0}…", entry.Name)
                        : Loc.F("Descargando {0} de {1}: {2}", i + 1, files.Count, entry.Name));
                }

                StorageFile target = await folder.CreateFileAsync(Graph.SafeName(entry.Name), CreationCollisionOption.GenerateUniqueName);
                try
                {
                    var reporter = new Progress<double>(value => { if (progress != null) progress(value); });
                    await Graph.DownloadAsync(entry, target, reporter, ct);
                    done++;
                }
                catch (Exception)
                {
                    try { await target.DeleteAsync(); } catch (Exception) { }
                    throw;
                }
            }
            return done;
        }

        // Abre un archivo con la app que corresponda; si no hay una predeterminada deja elegir
        public static async Task<bool> LaunchAsync(StorageFile file)
        {
            try
            {
                PinLock.ExpectExternalApp();
                bool opened = await Windows.System.Launcher.LaunchFileAsync(file);
                if (!opened)
                {
                    var options = new Windows.System.LauncherOptions { DisplayApplicationPicker = true };
                    PinLock.ExpectExternalApp();
                    opened = await Windows.System.Launcher.LaunchFileAsync(file, options);
                }
                return opened;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void ShowToast(string title, string text)
        {
            try
            {
                var xml = Windows.UI.Notifications.ToastNotificationManager.GetTemplateContent(Windows.UI.Notifications.ToastTemplateType.ToastText02);
                var texts = xml.GetElementsByTagName("text");
                texts[0].AppendChild(xml.CreateTextNode(title));
                texts[1].AppendChild(xml.CreateTextNode(text));
                Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier().Show(new Windows.UI.Notifications.ToastNotification(xml));
            }
            catch (Exception) { }
        }

        // Rellena el contenido que se envía al compartir: los archivos (copias en el teléfono) o sus vínculos.
        // Se llama desde DataRequested con el aplazamiento (deferral) ya tomado.
        // Vínculos ya creados: se arma el mensaje sin esperar nada de la red
        public static void FillShareLinks(DataRequestedEventArgs args, IList<DriveEntry> entries, IList<string> urls)
        {
            args.Request.Data.Properties.Title = entries.Count == 1 ? entries[0].Name : Loc.T("Vínculos de OneDrive");
            args.Request.Data.SetText(Loc.T("Compartido a través de Win10Drive") + "\n" + string.Join("\n", urls));
        }

        public static async Task FillShareAsync(DataRequestedEventArgs args, IList<DriveEntry> entries, bool links)
        {
            if (links)
            {
                var urls = new List<string>();
                foreach (DriveEntry entry in entries)
                {
                    urls.Add(await Graph.CreateLinkAsync(entry.Id));
                }

                args.Request.Data.Properties.Title = entries.Count == 1 ? entries[0].Name : Loc.T("Vínculos de OneDrive");
                // Solo texto (mensaje + vínculo): si también se enviara como "vínculo web", varias apps lo mostrarían dos veces
                args.Request.Data.SetText(Loc.T("Compartido a través de Win10Drive") + "\n" + string.Join("\n", urls));
            }
            else
            {
                var ready = new List<IStorageItem>();
                foreach (DriveEntry entry in entries)
                {
                    ready.Add(await Graph.GetLocalCopyAsync(entry, null, CancellationToken.None));
                }

                args.Request.Data.Properties.Title = entries.Count == 1 ? entries[0].Name : Loc.T("Archivos de OneDrive");
                args.Request.Data.SetStorageItems(ready);
            }
        }
    }
}
