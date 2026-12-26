using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Markup;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Win10Drive
{
    public enum FileKind
    {
        Folder, Image, Video, Audio, Pdf, Word, Excel, PowerPoint, OneNote, Text, Archive, App, Code, Book, Disc, Other
    }

    // Medición de tiempos para pruebas internas: cuánto tarda cada proceso desde que se abre la app
    public static class Perf
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly List<string> Lines = new List<string>();
        private static readonly Dictionary<string, long[]> Totals = new Dictionary<string, long[]>();   // cantidad, suma, máximo
        private static readonly object Gate = new object();
        private static long _firstThumb = -1;
        private static int _thumbsDone;
        private static DispatcherTimer _ui;
        private static long _lastTick;

        public static long Now { get { return Clock.ElapsedMilliseconds; } }

        public static void Mark(string text, long start = -1)
        {
            long now = Now;
            string ram = "";
            try { ram = "  | RAM " + (Windows.System.MemoryManager.AppMemoryUsage / 1048576) + " MB"; }
            catch (Exception) { }

            string line = "+" + now + " ms  " + (start >= 0 ? "[" + (now - start) + " ms]  " : "") + text + ram;
            lock (Gate)
            {
                if (Lines.Count >= 600) Lines.RemoveAt(0);
                Lines.Add(line);
            }
        }

        public static void Add(string name, long ms)
        {
            lock (Gate)
            {
                long[] t;
                if (!Totals.TryGetValue(name, out t)) { t = new long[3]; Totals[name] = t; }
                t[0]++;
                t[1] += ms;
                if (ms > t[2]) t[2] = ms;
            }
        }

        public static void ThumbDone(string source, long ms)
        {
            Add("miniatura (" + source + "): total", ms);

            int n;
            lock (Gate)
            {
                n = ++_thumbsDone;
                if (_firstThumb < 0) _firstThumb = Now;
            }
            if (n == 1 || n == 10 || n == 25 || n == 50 || n == 100 || n == 200) Mark("Miniaturas listas: " + n);
        }

        // Avisa cuando la pantalla se queda "congelada" más de lo normal
        public static void StartUiMonitor()
        {
            if (_ui != null) return;
            _ui = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _lastTick = Now;
            _ui.Tick += (s, e) =>
            {
                long now = Now;
                long gap = now - _lastTick - 100;
                _lastTick = now;
                if (gap > 250)
                {
                    Add("pantalla congelada (>250 ms)", gap);
                    if (gap > 700) Mark("Pantalla congelada " + gap + " ms");
                }
            };
            _ui.Start();
        }

        public static void Reset()
        {
            lock (Gate)
            {
                Lines.Clear();
                Totals.Clear();
                _firstThumb = -1;
                _thumbsDone = 0;
            }
            Mark("Medición reiniciada");
        }

        public static string Report()
        {
            var sb = new StringBuilder();
            lock (Gate)
            {
                sb.AppendLine("RESUMEN");
                sb.AppendLine("Tiempo desde que arrancó: " + Now + " ms");
                sb.AppendLine("Primera miniatura lista: " + (_firstThumb < 0 ? "todavía no" : "+" + _firstThumb + " ms"));
                sb.AppendLine("Límite de memoria: " + (MemoryProfile.IsLow ? "equipo de poca memoria" : "equipo normal"));
                try
                {
                    sb.AppendLine("RAM usada: " + Windows.System.MemoryManager.AppMemoryUsage / 1048576 + " MB de " + Windows.System.MemoryManager.AppMemoryUsageLimit / 1048576 + " MB");
                }
                catch (Exception) { }
                sb.AppendLine();
                sb.AppendLine("TOTALES (cantidad / promedio / máximo)");
                foreach (var pair in Totals.OrderBy(x => x.Key))
                {
                    long[] t = pair.Value;
                    sb.AppendLine(pair.Key + ": " + t[0] + " / " + (t[0] > 0 ? t[1] / t[0] : 0) + " ms / " + t[2] + " ms");
                }
                sb.AppendLine();
                sb.AppendLine("LÍNEA DE TIEMPO");
                foreach (string line in Lines) sb.AppendLine(line);
            }
            return sb.ToString();
        }
    }

    // Ajustes según la memoria del equipo: en teléfonos de 512 MB se usan valores más ligeros (en 1 GB o más, los normales)
    public static class MemoryProfile
    {
        private static int _tier = -1;   // 0 = poca memoria, 1 = normal

        private static int Detect()
        {
            try
            {
                // El límite que Windows da a la app: ronda los 150-190 MB en equipos de 512 MB y pasa de 300 MB desde 1 GB
                ulong limit = Windows.System.MemoryManager.AppMemoryUsageLimit;
                return limit < 260UL * 1024 * 1024 ? 0 : 1;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        public static bool IsLow
        {
            get
            {
                if (_tier < 0) _tier = Detect();
                return _tier == 0;
            }
        }

        public static int ThumbEntries { get { return IsLow ? 50 : 150; } }          // miniaturas en RAM
        public static int ThumbWidth { get { return IsLow ? 160 : 220; } }           // ancho al decodificar cada miniatura
        public static int PreviewWidth { get { return IsLow ? 800 : 1280; } }        // vista previa del visor
        public static int OriginalWidth { get { return IsLow ? 1280 : 1600; } }      // foto original en el visor
        public static long MaxOriginalBytes { get { return IsLow ? 8L * 1024 * 1024 : 25L * 1024 * 1024; } }

        // true si la app ya usa más del 80% de la memoria que Windows le permite
        public static bool UnderPressure
        {
            get
            {
                try
                {
                    return Windows.System.MemoryManager.AppMemoryUsage > Windows.System.MemoryManager.AppMemoryUsageLimit * 0.8;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }
    }

    // Miniaturas en memoria: se guardan solo las últimas usadas, para no agotar la RAM en teléfonos de 1 o 2 GB
    public static class ThumbnailCache
    {
        private static readonly Dictionary<string, BitmapImage> Items = new Dictionary<string, BitmapImage>();
        private static readonly LinkedList<string> Order = new LinkedList<string>();

        public static BitmapImage Get(string key)
        {
            BitmapImage bitmap;
            if (!Items.TryGetValue(key, out bitmap)) return null;

            Order.Remove(key);
            Order.AddFirst(key);
            return bitmap;
        }

        public static void Put(string key, BitmapImage bitmap)
        {
            if (Items.ContainsKey(key)) Order.Remove(key);
            Items[key] = bitmap;
            Order.AddFirst(key);

            int max = MemoryProfile.UnderPressure ? Math.Min(MemoryProfile.ThumbEntries, 30) : MemoryProfile.ThumbEntries;
            while (Items.Count > max)
            {
                string oldest = Order.Last.Value;
                Order.RemoveLast();
                Items.Remove(oldest);
            }
        }

        public static void Clear()
        {
            Items.Clear();
            Order.Clear();
        }
    }

    // Miniaturas de OneDrive guardadas como archivos pequeños en el teléfono (no se vuelven a bajar)
    public static class ThumbnailStore
    {
        private static readonly SemaphoreSlim Limiter = new SemaphoreSlim(4, 4);
        private static StorageFolder _folder;

        private static async Task<StorageFolder> GetFolderAsync()
        {
            if (_folder == null)
            {
                _folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("thumbs", CreationCollisionOption.OpenIfExists);
            }
            return _folder;
        }

        private static string _dir;

        private static string Dir
        {
            get
            {
                if (_dir == null) _dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "thumbs");
                Directory.CreateDirectory(_dir);   // si se limpió la caché, se vuelve a crear
                return _dir;
            }
        }

        public static async Task<BitmapImage> LoadAsync(string id)
        {
            long t0 = Perf.Now;
            string source = "disco";

            string path = Path.Combine(Dir, Graph.SafeName(id) + ".jpg");

            long t1 = Perf.Now;
            bool exists = await Task.Run(() => File.Exists(path));
            Perf.Add("miniatura: buscar archivo en disco", Perf.Now - t1);

            if (!exists)
            {
                source = "red";
                byte[] bytes;
                long t2 = Perf.Now;
                await Limiter.WaitAsync();
                Perf.Add("miniatura: espera en cola de descarga", Perf.Now - t2);
                long t3 = Perf.Now;
                try { bytes = await Graph.GetThumbnailBytesAsync(id, "medium"); }
                finally { Limiter.Release(); }
                Perf.Add("miniatura: descarga", Perf.Now - t3);

                if (bytes == null || bytes.Length == 0) return null;

                long t4 = Perf.Now;
                await Task.Run(() => File.WriteAllBytes(path, bytes));
                Perf.Add("miniatura: guardar en disco", Perf.Now - t4);
            }

            long t5 = Perf.Now;
            var bitmap = new BitmapImage { DecodePixelWidth = MemoryProfile.ThumbWidth };
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (IRandomAccessStream stream = fs.AsRandomAccessStream())
            {
                await bitmap.SetSourceAsync(stream);
            }
            Perf.Add("miniatura: abrir y decodificar", Perf.Now - t5);

            Perf.ThumbDone(source, Perf.Now - t0);
            return bitmap;
        }

        public static async Task<BitmapImage> DecodeAsync(byte[] bytes, int decodeWidth)
        {
            // Se pasa por un archivo temporal: es el mismo camino que usan las miniaturas
            StorageFile temp = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                Guid.NewGuid().ToString("N") + ".tmp", CreationCollisionOption.ReplaceExisting);
            try
            {
                await FileIO.WriteBytesAsync(temp, bytes);

                var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
                using (IRandomAccessStream stream = await temp.OpenAsync(FileAccessMode.Read))
                {
                    await bitmap.SetSourceAsync(stream);
                }
                return bitmap;
            }
            finally
            {
                try { await temp.DeleteAsync(); } catch (Exception) { }
            }
        }

        // Fotos JPEG del teléfono: se giran según la orientación guardada en la foto (EXIF), para que las verticales no salgan acostadas
        public static async Task<BitmapImage> DecodeOrientedAsync(byte[] bytes, int maxSide)
        {
            try
            {
                using (var input = new InMemoryRandomAccessStream())
                {
                    await input.WriteAsync(bytes.AsBuffer());
                    input.Seek(0);

                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);
                    if (decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId) return await DecodeAsync(bytes, maxSide);

                    int orientation = 1;
                    try
                    {
                        var properties = await decoder.BitmapProperties.GetPropertiesAsync(new[] { "System.Photo.Orientation" });
                        BitmapTypedValue value;
                        if (properties.TryGetValue("System.Photo.Orientation", out value) && value.Value is ushort) orientation = (ushort)value.Value;
                    }
                    catch (Exception) { }

                    if (orientation < 2 || orientation > 8) return await DecodeAsync(bytes, maxSide);

                    // Se reduce primero (para cuidar la memoria) y después se gira
                    double scale = Math.Min(1.0, (double)maxSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                    uint w = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale));
                    uint h = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale));
                    var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h };

                    byte[] source;
                    using (SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                        transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage))
                    {
                        var buffer = new Windows.Storage.Streams.Buffer((uint)(w * h * 4));
                        bitmap.CopyToBuffer(buffer);
                        source = buffer.ToArray();
                    }

                    bool swap = orientation >= 5;
                    int dw = swap ? (int)h : (int)w;
                    int dh = swap ? (int)w : (int)h;
                    int sw = (int)w, sh = (int)h;
                    var result = new byte[source.Length];

                    for (int y = 0; y < dh; y++)
                    {
                        for (int x = 0; x < dw; x++)
                        {
                            int sx, sy;
                            switch (orientation)
                            {
                                case 2: sx = sw - 1 - x; sy = y; break;
                                case 3: sx = sw - 1 - x; sy = sh - 1 - y; break;
                                case 4: sx = x; sy = sh - 1 - y; break;
                                case 5: sx = y; sy = x; break;
                                case 6: sx = y; sy = sh - 1 - x; break;
                                case 7: sx = sw - 1 - y; sy = sh - 1 - x; break;
                                default: sx = sw - 1 - y; sy = x; break;   // 8
                            }
                            int from = (sy * sw + sx) * 4;
                            int to = (y * dw + x) * 4;
                            result[to] = source[from];
                            result[to + 1] = source[from + 1];
                            result[to + 2] = source[from + 2];
                            result[to + 3] = source[from + 3];
                        }
                    }

                    using (SoftwareBitmap rotated = SoftwareBitmap.CreateCopyFromBuffer(result.AsBuffer(), BitmapPixelFormat.Bgra8, dw, dh, BitmapAlphaMode.Ignore))
                    using (var output = new InMemoryRandomAccessStream())
                    {
                        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output);
                        encoder.SetSoftwareBitmap(rotated);
                        await encoder.FlushAsync();
                        output.Seek(0);

                        var image = new BitmapImage();
                        await image.SetSourceAsync(output);
                        return image;
                    }
                }
            }
            catch (Exception)
            {
                return await DecodeAsync(bytes, maxSide);
            }
        }

        public static async Task TrimAsync()
        {
            long started = Perf.Now;
            try
            {
                long maxBytes = (long)AppSettings.CacheLimitMb * 1024L * 1024L;
                string dir = Dir;

                await Task.Run(() =>
                {
                    var files = new DirectoryInfo(dir).GetFiles();
                    Perf.Mark("Caché de miniaturas: " + files.Length + " archivos", started);

                    long total = 0;
                    foreach (FileInfo f in files) total += f.Length;
                    if (total <= maxBytes) return;

                    foreach (FileInfo f in files.OrderBy(x => x.LastWriteTimeUtc))
                    {
                        if (total <= maxBytes * 8 / 10) break;
                        try { long size = f.Length; f.Delete(); total -= size; }
                        catch (Exception) { }
                    }
                    Perf.Mark("Caché de miniaturas: limpieza terminada", started);
                });
            }
            catch (Exception) { }
        }

        // Foto de perfil: se guarda en el teléfono y se vuelve a bajar como mucho cada 12 horas
        public static async Task<BitmapImage> LoadProfileAsync(bool allowDownload)
        {
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.TryGetItemAsync("profile.jpg") as StorageFile;

                if (allowDownload)
                {
                    bool stale = file == null;
                    if (!stale)
                    {
                        var properties = await file.GetBasicPropertiesAsync();
                        stale = DateTimeOffset.Now - properties.DateModified > TimeSpan.FromHours(12);
                    }

                    if (stale)
                    {
                        byte[] bytes = await Graph.GetProfilePhotoBytesAsync();
                        if (bytes != null && bytes.Length > 0)
                        {
                            file = await ApplicationData.Current.LocalFolder.CreateFileAsync("profile.jpg", CreationCollisionOption.ReplaceExisting);
                            await FileIO.WriteBytesAsync(file, bytes);
                        }
                    }
                }

                if (file == null) return null;

                var bitmap = new BitmapImage { DecodePixelWidth = 96 };
                using (IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read))
                {
                    await bitmap.SetSourceAsync(stream);
                }
                return bitmap;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Espacio que ocupan en el teléfono las miniaturas y las listas guardadas
        public static async Task<long> GetSizeAsync()
        {
            long total = 0;
            foreach (string name in new[] { "thumbs", "lists" })
            {
                try
                {
                    StorageFolder folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(name) as StorageFolder;
                    if (folder == null) continue;
                    foreach (StorageFile file in await folder.GetFilesAsync())
                    {
                        total += (long)(await file.GetBasicPropertiesAsync()).Size;
                    }
                }
                catch (Exception) { }
            }
            return total;
        }

        // Al cerrar sesión (o al limpiar la caché) se borran las miniaturas y listas guardadas
        public static async Task ClearAsync()
        {
            try
            {
                IStorageItem lists = await ApplicationData.Current.LocalFolder.TryGetItemAsync("lists");
                if (lists != null) await lists.DeleteAsync();
            }
            catch (Exception) { }

            try
            {
                IStorageItem profile = await ApplicationData.Current.LocalFolder.TryGetItemAsync("profile.jpg");
                if (profile != null) await profile.DeleteAsync();
            }
            catch (Exception) { }

            try
            {
                ThumbnailCache.Clear();
                _folder = null;
                IStorageItem folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync("thumbs");
                if (folder != null) await folder.DeleteAsync();
            }
            catch (Exception) { }
        }
    }

    // Un archivo o carpeta de OneDrive
    // Listas de Fotos, Videos y Documentos guardadas en el teléfono: al abrir el hub aparecen al instante y luego se actualizan
    public static class ListStore
    {
        public static async Task SaveAsync(string key, List<DriveEntry> list)
        {
            try
            {
                var array = new Windows.Data.Json.JsonArray();
                foreach (DriveEntry entry in list)
                {
                    var o = new Windows.Data.Json.JsonObject();
                    o["i"] = Windows.Data.Json.JsonValue.CreateStringValue(entry.Id ?? "");
                    o["n"] = Windows.Data.Json.JsonValue.CreateStringValue(entry.Name ?? "");
                    o["s"] = Windows.Data.Json.JsonValue.CreateNumberValue(entry.Size);
                    o["m"] = Windows.Data.Json.JsonValue.CreateNumberValue(entry.Modified.ToUnixTimeSeconds());
                    o["t"] = Windows.Data.Json.JsonValue.CreateStringValue(entry.MimeType ?? "");
                    o["f"] = Windows.Data.Json.JsonValue.CreateBooleanValue(entry.IsFolder);
                    o["c"] = Windows.Data.Json.JsonValue.CreateNumberValue(entry.ChildCount);
                    array.Add(o);
                }

                string text = array.Stringify();
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "lists", key + ".json");
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, text, Encoding.UTF8);
                });
            }
            catch (Exception) { }
        }

        public static async Task<List<DriveEntry>> LoadAsync(string key)
        {
            try
            {
                // System.IO es bastante más rápido que StorageFile para archivos pequeños de la propia app
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "lists", key + ".json");
                string text = await Task.Run(() => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null);
                if (text == null) return null;

                Windows.Data.Json.JsonArray array;
                if (!Windows.Data.Json.JsonArray.TryParse(text, out array)) return null;

                var list = new List<DriveEntry>();
                foreach (Windows.Data.Json.IJsonValue value in array)
                {
                    Windows.Data.Json.JsonObject o = value.GetObject();
                    var entry = new DriveEntry
                    {
                        Id = o.GetNamedString("i", ""),
                        Name = o.GetNamedString("n", ""),
                        IsFolder = o.GetNamedBoolean("f", false),
                        ChildCount = (int)o.GetNamedNumber("c", 0),
                        Size = (long)o.GetNamedNumber("s", 0),
                        Modified = DateTimeOffset.FromUnixTimeSeconds((long)o.GetNamedNumber("m", 0)),
                        MimeType = o.GetNamedString("t", "")
                    };
                    if (entry.Id.Length == 0) continue;
                    entry.Classify();
                    list.Add(entry);
                }
                return list;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Huella de una lista: sirve para saber si lo recién bajado es distinto de lo guardado
        public static long Signature(List<DriveEntry> list)
        {
            unchecked
            {
                long hash = 17 + list.Count;
                foreach (DriveEntry entry in list)
                {
                    hash = hash * 31 + (entry.Id ?? "").GetHashCode();
                    hash = hash * 31 + (entry.Name ?? "").GetHashCode();
                    hash = hash * 31 + entry.Size;
                    hash = hash * 31 + entry.ChildCount;
                    hash = hash * 31 + entry.Modified.ToUnixTimeSeconds();
                }
                return hash;
            }
        }
    }

    public class DriveEntry : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public string Id { get; set; }
        public string Name { get; set; }
        public bool IsFolder { get; set; }
        public long Size { get; set; }
        public int ChildCount { get; set; }
        public DateTimeOffset Modified { get; set; }
        public string MimeType { get; set; }

        // El visor lo marca al eliminar el archivo; la lista principal lo quita al volver
        public bool IsDeleted { get; set; }

        public FileKind Kind { get; private set; }

        private static readonly Dictionary<string, FileKind> Kinds = BuildKinds();

        private static Dictionary<string, FileKind> BuildKinds()
        {
            var map = new Dictionary<string, FileKind>();
            Action<FileKind, string> add = (kind, list) =>
            {
                foreach (string extension in list.Split(' ')) map["." + extension] = kind;
            };

            add(FileKind.Image, "jpg jpeg png bmp gif tif tiff webp");
            add(FileKind.Video, "mp4 wmv avi mov m4v mkv 3gp");
            add(FileKind.Audio, "mp3 wav wma m4a aac flac ogg");
            add(FileKind.Pdf, "pdf");
            add(FileKind.Word, "doc docx dot dotx rtf odt");
            add(FileKind.Excel, "xls xlsx xlsm xlsb csv ods");
            add(FileKind.PowerPoint, "ppt pptx pps ppsx odp");
            add(FileKind.OneNote, "one onetoc2");
            add(FileKind.Text, "txt log md ini");
            add(FileKind.Code, "html htm css js py cs xaml xml json cpp h java php sql");
            add(FileKind.App, "appx appxbundle msix msixbundle xap apk exe msi");
            add(FileKind.Book, "epub mobi");
            add(FileKind.Disc, "iso img");
            add(FileKind.Archive, "zip rar 7z gz tar");
            return map;
        }

        // Define el tipo según la extensión; se llama al crear el elemento y al renombrarlo
        public void Classify()
        {
            if (IsFolder)
            {
                Kind = FileKind.Folder;
                return;
            }

            FileKind kind;
            string extension = Path.GetExtension(Name ?? "").ToLowerInvariant();
            Kind = Kinds.TryGetValue(extension, out kind) ? kind : FileKind.Other;
        }

        // Después de renombrar: actualiza el nombre y todo lo que depende de él
        // Actualiza los datos con lo recién bajado de OneDrive sin reemplazar el elemento (la lista no parpadea)
        public void UpdateFrom(DriveEntry fresh)
        {
            if (fresh.Name != Name) { Name = fresh.Name; Classify(); }
            Size = fresh.Size;
            ChildCount = fresh.ChildCount;
            Modified = fresh.Modified;
            MimeType = fresh.MimeType;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Name"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Subtitle"));
        }

        public void ApplyName(string newName)
        {
            Name = newName;
            Classify();
            _failed = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        public bool IsMedia
        {
            get { return Kind == FileKind.Image || Kind == FileKind.Video; }
        }

        // Letra o texto dentro del cuadro de color (Office, PDF y tipos sin dibujo); vacío si el tipo tiene dibujo
        public string KindLabel
        {
            get
            {
                switch (Kind)
                {
                    case FileKind.Folder:
                    case FileKind.Image:
                    case FileKind.Video:
                    case FileKind.Audio:
                    case FileKind.Text:
                    case FileKind.Archive:
                    case FileKind.App:
                    case FileKind.Code:
                    case FileKind.Book:
                    case FileKind.Disc:
                    case FileKind.Word:
                    case FileKind.Excel:
                    case FileKind.PowerPoint:
                    case FileKind.OneNote:
                        return "";
                    case FileKind.Pdf: return "PDF";
                    default:
                        string extension = Path.GetExtension(Name ?? "").TrimStart('.').ToUpperInvariant();
                        if (extension.Length == 0) return "?";
                        return extension.Length > 4 ? extension.Substring(0, 4) : extension;
                }
            }
        }

        // Dibujos planos (cuadrícula de 48 x 48) que se ven mientras no hay miniatura
        private static string IconPathData(FileKind kind)
        {
            switch (kind)
            {
                case FileKind.Image: return "F0 M7.5,8.8 L10,9.2 V38 H33.3 L32.5,43.2 L2.8,38.5 Z M12,6 H42 V36 H12 Z M16,31 L24,18 L29,26 L32,22 L38,31 Z M37,13 A3,3 0 1 1 31,13 A3,3 0 1 1 37,13 Z";
                case FileKind.Video: return "F0 M12,10 H36 A5,5 0 0 1 41,15 V33 A5,5 0 0 1 36,38 H12 A5,5 0 0 1 7,33 V15 A5,5 0 0 1 12,10 Z M20,17 L33,24 L20,31 Z";
                case FileKind.Audio: return "F0 M11,6 H29 L38,15 V42 H11 Z M14,25 H17 L22,21 V33 L17,29 H14 Z M24.5,24 Q27,27 24.5,30 L26,31.3 Q29.5,27 26,22.7 Z M28.5,20.5 Q33,27 28.5,33.5 L30.2,35 Q36,27 30.2,19 Z";
                case FileKind.Text: return "F0 M11,6 H27 V15 H38 V42 H11 Z M30,6 L38,14 H30 Z M16,20 H33 V22.6 H16 Z M16,25.5 H33 V28.1 H16 Z M16,31 H33 V33.6 H16 Z M16,36.5 H28 V39 H16 Z";
                case FileKind.Archive: return "F0 M12,6 H29 L38,15 V42 H12 Z M21,10 H25 V14 H21 Z M25,14 H29 V18 H25 Z M21,18 H25 V22 H21 Z M25,22 H29 V26 H25 Z M21,29 H29 V38 H21 Z";
                case FileKind.App: return "F0 M5,8 H43 V40 H5 Z M8,16 H40 V37 H8 Z M14,21 H23 V27 H14 Z M25,21 H34 V27 H25 Z M14,29 H23 V35 H14 Z M25,29 H34 V35 H25 Z";
                case FileKind.Code: return "M18,14 L6,24 L18,34 L21.5,30.5 L14,24 L21.5,17.5 Z M30,14 L42,24 L30,34 L26.5,30.5 L34,24 L26.5,17.5 Z M25.5,8 L29.5,9 L22.5,40 L18.5,39 Z";
                case FileKind.Book: return "F0 M24,12 C18,8 11,8 5,10 V37 C11,35 18,35 24,39 C30,35 37,35 43,37 V10 C37,8 30,8 24,12 Z M23,14 H25 V37 H23 Z";
                case FileKind.Word: return "F0 M11,6 H30 L38,14 V42 H11 Z M16,12 H25 V17 H16 Z M16,21 H33 V24 H16 Z M16,27 H33 V30 H16 Z M16,33 H28 V36 H16 Z";
                case FileKind.Excel: return "F0 M7,8 H41 V40 H7 Z M10,11 H19 V18 H10 Z M21,11 H38 V18 H21 Z M10,20 H19 V28 H10 Z M21,20 H38 V28 H21 Z M10,30 H19 V37 H10 Z M21,30 H38 V37 H21 Z";
                case FileKind.PowerPoint: return "F0 M5,9 H43 V33 H5 Z M8,12 H40 V30 H8 Z M13,20 H18 V27 H13 Z M21,16 H26 V27 H21 Z M29,18 H34 V27 H29 Z M22,33 H26 V39 H22 Z M15,39 H33 V42 H15 Z";
                case FileKind.OneNote: return "F0 M15,6 H40 V42 H15 Z M20,13 H35 V17 H20 Z M20,21 H35 V25 H20 Z M20,29 H35 V33 H20 Z M7,10 H12 V14 H7 Z M7,22 H12 V26 H7 Z M7,34 H12 V38 H7 Z";
                case FileKind.Disc: return "F0 M6,24 A18,18 0 0 1 42,24 A18,18 0 0 1 6,24 Z M19,24 A5,5 0 0 1 29,24 A5,5 0 0 1 19,24 Z";
                default: return null;
            }
        }

        public Geometry IconGeometry
        {
            get
            {
                // Cada elemento necesita su propia copia: un mismo Geometry no se puede compartir entre dos dibujos
                string data = IconPathData(Kind);
                if (data == null) return null;
                try { return (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data); }
                catch (Exception) { return null; }
            }
        }

        public Visibility IconGlyphVisibility
        {
            get { return IconPathData(Kind) != null ? Visibility.Visible : Visibility.Collapsed; }
        }

        private static readonly Dictionary<FileKind, Brush> BrushCache = new Dictionary<FileKind, Brush>();

        private static Color Hex(string rgb)
        {
            return Color.FromArgb(255,
                Convert.ToByte(rgb.Substring(0, 2), 16),
                Convert.ToByte(rgb.Substring(2, 2), 16),
                Convert.ToByte(rgb.Substring(4, 2), 16));
        }

        public Brush IconBrush
        {
            get
            {
                Brush brush;
                if (!BrushCache.TryGetValue(Kind, out brush))
                {
                    string color;
                    switch (Kind)
                    {
                        case FileKind.Folder: color = "F2B705"; break;
                        case FileKind.Image: color = "2D6A4F"; break;
                        case FileKind.Video: color = "34495E"; break;
                        case FileKind.Audio: color = "00897B"; break;
                        case FileKind.Pdf: color = "D93025"; break;
                        case FileKind.Word: color = "2B579A"; break;
                        case FileKind.Excel: color = "217346"; break;
                        case FileKind.PowerPoint: color = "D24726"; break;
                        case FileKind.OneNote: color = "7719AA"; break;
                        case FileKind.Text: color = "6B6B6B"; break;
                        case FileKind.Archive: color = "8A5CC2"; break;
                        case FileKind.App: color = "3F6FB5"; break;
                        case FileKind.Code: color = "455A64"; break;
                        case FileKind.Book: color = "8D6244"; break;
                        case FileKind.Disc: color = "6B7C93"; break;
                        default: color = "5F6B7A"; break;
                    }
                    // Las carpetas no llevan cuadro de color: solo el dibujo de la carpeta
                    brush = Kind == FileKind.Folder ? new SolidColorBrush(Windows.UI.Colors.Transparent) : new SolidColorBrush(Hex(color));
                    BrushCache[Kind] = brush;
                }
                return brush;
            }
        }

        public Visibility LabelVisibility
        {
            get { return (IsFolder || string.IsNullOrEmpty(KindLabel)) ? Visibility.Collapsed : Visibility.Visible; }
        }

        public Visibility FolderGlyphVisibility
        {
            get { return IsFolder ? Visibility.Visible : Visibility.Collapsed; }
        }

        public Visibility VideoBadgeVisibility
        {
            get { return Kind == FileKind.Video ? Visibility.Visible : Visibility.Collapsed; }
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";

            double kb = bytes / 1024.0;
            if (kb < 1024) return string.Format(Loc.Culture, "{0:0} KB", kb);

            double mb = kb / 1024.0;
            if (mb < 1024) return string.Format(Loc.Culture, "{0:0.#} MB", mb);

            return string.Format(Loc.Culture, "{0:0.##} GB", mb / 1024.0);
        }

        public string Subtitle
        {
            get
            {
                if (IsFolder)
                {
                    return ChildCount == 1 ? Loc.T("1 elemento") : Loc.F("{0} elementos", ChildCount);
                }
                return Modified.LocalDateTime.ToString("d MMM yyyy", Loc.Culture) + " · " + FormatSize(Size);
            }
        }

        private bool _loading;
        private bool _failed;

        public BitmapImage Thumbnail
        {
            get
            {
                if (!IsMedia) return null;

                BitmapImage bitmap = ThumbnailCache.Get(Id);
                if (bitmap != null) Perf.Add("miniatura: ya estaba en memoria", 0);
                if (bitmap == null && !_loading && !_failed)
                {
                    _loading = true;
                    var ignored = LoadThumbnailAsync();
                }
                return bitmap;
            }
        }

        private async Task LoadThumbnailAsync()
        {
            try
            {
                BitmapImage bitmap = await ThumbnailStore.LoadAsync(Id);
                if (bitmap != null)
                {
                    ThumbnailCache.Put(Id, bitmap);
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Thumbnail"));
                }
                else
                {
                    _failed = true;
                }
            }
            catch (Exception)
            {
                _failed = true;
            }
            finally
            {
                _loading = false;
            }
        }

        private BitmapImage _preview;

        // 0 = sin cargar, 1 = cargando, 2 = vista previa lista, 3 = original listo
        public int PreviewState { get; set; }

        public BitmapImage Preview
        {
            get { return _preview; }
            set
            {
                _preview = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Preview"));
            }
        }
    }
}
