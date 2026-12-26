using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Background;
using Windows.Data.Json;
using Windows.Networking.Connectivity;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Search;
using Windows.Storage.Streams;

namespace Win10Drive
{
    public class SyncFolder
    {
        public string Id;          // identificador propio
        public string Name;        // nombre de la carpeta
        public string Path;        // ruta en el teléfono (solo para mostrarla)
        public string Token;       // permiso guardado para volver a abrirla
        public string Dest;        // documents, music, photos o custom
        public string DestName;    // nombre real de la carpeta en OneDrive (cuando ya se sincronizó)

        public string DestinationText()
        {
            if (!string.IsNullOrEmpty(DestName)) return DestName;
            switch (Dest)
            {
                case "documents": return Loc.T("Documentos");
                case "music": return Loc.T("Música");
                case "photos": return Loc.T("Imágenes");
                default: return Name;
            }
        }
    }

    public static class SyncStore
    {
        private static List<SyncFolder> _folders;
        private static Dictionary<string, string> _index;
        private static bool _indexDirty;

        private static string Dir
        {
            get
            {
                string dir = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "sync");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static List<SyncFolder> Folders
        {
            get
            {
                if (_folders == null) LoadFolders();
                return _folders;
            }
        }

        private static void LoadFolders()
        {
            _folders = new List<SyncFolder>();
            try
            {
                string path = System.IO.Path.Combine(Dir, "folders.json");
                if (!File.Exists(path)) return;

                JsonArray array;
                if (!JsonArray.TryParse(File.ReadAllText(path, Encoding.UTF8), out array)) return;
                foreach (IJsonValue value in array)
                {
                    JsonObject o = value.GetObject();
                    var folder = new SyncFolder
                    {
                        Id = GraphJson.Str(o, "id"),
                        Name = GraphJson.Str(o, "name"),
                        Path = GraphJson.Str(o, "path"),
                        Token = GraphJson.Str(o, "token"),
                        Dest = GraphJson.Str(o, "dest") ?? "custom",
                        DestName = GraphJson.Str(o, "destName")
                    };
                    if (folder.Id != null && folder.Token != null) _folders.Add(folder);
                }
            }
            catch (Exception) { }
        }

        public static void Save()
        {
            try
            {
                var array = new JsonArray();
                foreach (SyncFolder f in Folders)
                {
                    var o = new JsonObject();
                    o["id"] = JsonValue.CreateStringValue(f.Id);
                    o["name"] = JsonValue.CreateStringValue(f.Name ?? "");
                    o["path"] = JsonValue.CreateStringValue(f.Path ?? "");
                    o["token"] = JsonValue.CreateStringValue(f.Token);
                    o["dest"] = JsonValue.CreateStringValue(f.Dest ?? "custom");
                    if (f.DestName != null) o["destName"] = JsonValue.CreateStringValue(f.DestName);
                    array.Add(o);
                }
                File.WriteAllText(System.IO.Path.Combine(Dir, "folders.json"), array.Stringify(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        public static void Remove(SyncFolder folder)
        {
            Folders.Remove(folder);
            Save();
            try { StorageApplicationPermissions.FutureAccessList.Remove(folder.Token); }
            catch (Exception) { }

            EnsureIndex();
            string prefix = folder.Id + "|";
            foreach (string key in _index.Keys.Where(k => k.StartsWith(prefix)).ToList()) _index.Remove(key);
            _indexDirty = true;
            SaveIndex();
        }

        // Carpetas conocidas de Windows: van a la carpeta equivalente de OneDrive; el resto se crea con su nombre
        public static string Classify(string name)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            if (n == "documents" || n == "documentos" || n == "dokumente") return "documents";
            if (n == "music" || n == "música" || n == "musica" || n == "musik") return "music";
            if (n == "pictures" || n == "imágenes" || n == "imagenes" || n == "fotos" || n == "photos" || n == "camera roll" || n == "bilder") return "photos";
            return "custom";
        }

        private static bool GetBool(string key, bool fallback)
        {
            try
            {
                object v = ApplicationData.Current.LocalSettings.Values[key];
                return v is bool ? (bool)v : fallback;
            }
            catch (Exception) { return fallback; }
        }

        private static void SetValue(string key, object value)
        {
            try { ApplicationData.Current.LocalSettings.Values[key] = value; }
            catch (Exception) { }
        }

        public static bool Auto
        {
            get { return GetBool("SyncAuto", true); }
            set { SetValue("SyncAuto", value); }
        }

        public static bool WifiOnly
        {
            get { return GetBool("SyncWifiOnly", true); }
            set { SetValue("SyncWifiOnly", value); }
        }

        public static long LastRunTicks
        {
            get
            {
                try
                {
                    object v = ApplicationData.Current.LocalSettings.Values["SyncLastRun"];
                    return v is long ? (long)v : 0;
                }
                catch (Exception) { return 0; }
            }
            set { SetValue("SyncLastRun", value); }
        }

        private static void EnsureIndex()
        {
            if (_index != null) return;
            _index = new Dictionary<string, string>();
            try
            {
                string path = System.IO.Path.Combine(Dir, "index.tsv");
                if (!File.Exists(path)) return;
                foreach (string line in File.ReadLines(path, Encoding.UTF8))
                {
                    int tab = line.LastIndexOf('\t');
                    if (tab > 0) _index[line.Substring(0, tab)] = line.Substring(tab + 1);
                }
            }
            catch (Exception) { }
        }

        public static string IndexGet(string key)
        {
            EnsureIndex();
            string value;
            return _index.TryGetValue(key.Replace('\t', ' '), out value) ? value : null;
        }

        public static void IndexSet(string key, string value)
        {
            EnsureIndex();
            _index[key.Replace('\t', ' ')] = value;
            _indexDirty = true;
        }

        public static void SaveIndex()
        {
            if (_index == null || !_indexDirty) return;
            try
            {
                var builder = new StringBuilder();
                foreach (KeyValuePair<string, string> pair in _index)
                {
                    builder.Append(pair.Key.Replace('\n', ' ').Replace('\r', ' ')).Append('\t').Append(pair.Value).Append('\n');
                }
                File.WriteAllText(System.IO.Path.Combine(Dir, "index.tsv"), builder.ToString(), Encoding.UTF8);
                _indexDirty = false;
            }
            catch (Exception) { }
        }
    }

    public class SyncFailure
    {
        public string Path;
        public string Reason;
    }

    public class SyncSummary
    {
        public int Uploaded;
        public int Skipped;
        public int Failed;
        public bool Cancelled;
        public string Error;
        public string Warning;
    }

    // Sube a OneDrive el contenido de las carpetas elegidas. Solo sube: nunca borra nada en el teléfono ni en OneDrive.
    public static class SyncEngine
    {
        private static CancellationTokenSource _cts;
        private static DateTime _lastAuto = DateTime.MinValue;
        private static bool _background;           // true cuando la ejecuta Windows en segundo plano
        private static DateTime _deadline = DateTime.MaxValue;
        private const long BackgroundMaxBytes = 20L * 1024 * 1024;   // en segundo plano no se suben archivos más grandes

        // Señal interna: se acabó el tiempo que Windows da en segundo plano (no es un error)
        private class TimeUpException : Exception { }

        public static bool Running { get; private set; }
        public static string Status { get; private set; } = "";
        public static event Action Changed;

        public static int Total { get; private set; }
        public static int Processed { get; private set; }
        public static List<SyncFailure> Failures { get; private set; } = new List<SyncFailure>();
        private static double _fileFraction;
        private static DateTime _lastNotify = DateTime.MinValue;

        public static double Fraction
        {
            get { return Total > 0 ? Math.Min(1.0, (Processed + _fileFraction) / Total) : 0; }
        }

        private static void SetStatus(string text)
        {
            Status = text;
            Notify(true);
        }

        // Avisa a la pantalla; los avisos seguidos se espacian para no cargar la interfaz
        private static void Notify(bool force)
        {
            DateTime now = DateTime.UtcNow;
            if (!force && (now - _lastNotify).TotalMilliseconds < 200) return;
            _lastNotify = now;
            Action handler = Changed;
            if (handler != null) handler();
        }

        public static void Cancel()
        {
            CancellationTokenSource cts = _cts;
            if (cts != null) cts.Cancel();
        }

        public static bool OnWifi()
        {
            try
            {
                ConnectionProfile profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null || profile.NetworkAdapter == null) return false;
                return profile.NetworkAdapter.IanaInterfaceType == 71;   // 71 = Wi-Fi
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Sincronización automática al abrir la app (o al volver a ella): espera un poco para no competir con la carga inicial
        public static async Task AutoRunAsync(int delaySeconds)
        {
            try
            {
                await Task.Delay(delaySeconds * 1000);
                if (Running || !SyncStore.Auto || SyncStore.Folders.Count == 0 || !OneDriveAuth.IsSignedIn) return;
                if (SyncStore.WifiOnly && !OnWifi()) return;
                if ((DateTime.UtcNow - _lastAuto).TotalMinutes < 10) return;
                _lastAuto = DateTime.UtcNow;
                await RunAsync();
            }
            catch (Exception) { }
        }

        // Lo llama Windows cada ~15 minutos (tarea en segundo plano): tiene unos 30 s, así que sube un poco y sigue en la próxima
        public static async Task RunBackgroundAsync()
        {
            try
            {
                if (Running || !SyncStore.Auto || SyncStore.Folders.Count == 0 || !OneDriveAuth.IsSignedIn) return;
                if (SyncStore.WifiOnly && !OnWifi()) return;
                await RunAsync(true);
            }
            catch (Exception) { }
        }

        public static async Task<SyncSummary> RunAsync(bool background = false)
        {
            var summary = new SyncSummary();
            if (Running) return summary;

            Running = true;
            _background = background;
            _deadline = background ? DateTime.UtcNow.AddSeconds(22) : DateTime.MaxValue;
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            Total = 0;
            Processed = 0;
            _fileFraction = 0;
            Failures = new List<SyncFailure>();
            SetStatus("");

            try
            {
                if (!OneDriveAuth.IsSignedIn)
                {
                    summary.Error = Loc.T("Inicia sesión en OneDrive para sincronizar.");
                    return summary;
                }
                if (SyncStore.WifiOnly && !OnWifi())
                {
                    summary.Error = Loc.T("Esperando una red Wi-Fi.");
                    return summary;
                }

                // Primero se cuentan los archivos de todas las carpetas para poder mostrar el avance total
                var roots = new Dictionary<string, StorageFolder>();
                foreach (SyncFolder folder in SyncStore.Folders.ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        StorageFolder root = await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(folder.Token);
                        roots[folder.Id] = root;
                        if (!background) Total += (int)await root.CreateFileQueryWithOptions(DeepOptions()).GetItemCountAsync();
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { }
                    Notify(false);
                }

                foreach (SyncFolder folder in SyncStore.Folders.ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    StorageFolder root;
                    roots.TryGetValue(folder.Id, out root);
                    await SyncFolderAsync(folder, root, summary, ct);
                }
            }
            catch (OperationCanceledException)
            {
                summary.Cancelled = true;
            }
            catch (TimeUpException)
            {
                // Se acabó el tiempo de segundo plano: lo que falte se sube en la próxima vez
            }
            catch (GraphException ex)
            {
                summary.Error = ex.Message;
            }
            catch (Exception ex)
            {
                summary.Error = Loc.T("Error en Win10Drive") + ": " + ex.Message;
            }
            finally
            {
                SyncStore.SaveIndex();
                SyncStore.Save();
                if (!summary.Cancelled && summary.Error == null) SyncStore.LastRunTicks = DateTime.UtcNow.Ticks;
                bool wasBackground = _background;
                Running = false;
                _background = false;
                _cts = null;
                string text = Describe(summary);
                SetStatus(text);
                if (!wasBackground && !summary.Cancelled && (summary.Uploaded > 0 || summary.Failed > 0 || summary.Error != null))
                {
                    FileOps.ShowToast("Win10Drive", text);   // aviso al terminar
                }
            }
            return summary;
        }

        private static string Describe(SyncSummary s)
        {
            string text;
            if (s.Cancelled) text = Loc.T("Sincronización detenida.");
            else if (s.Error != null) text = s.Error;
            else text = Loc.F("Sincronización terminada: {0} subidos, {1} omitidos, {2} con error.", s.Uploaded, s.Skipped, s.Failed);
            if (s.Warning != null) text += "\n" + s.Warning;
            return text;
        }

        private static QueryOptions DeepOptions()
        {
            var options = new QueryOptions();
            options.FolderDepth = FolderDepth.Deep;
            options.IndexerOption = IndexerOption.DoNotUseIndexer;
            return options;
        }

        private static void AddFailure(SyncSummary summary, SyncFolder folder, StorageFile file, string reason)
        {
            summary.Failed++;
            if (Failures.Count < 300) Failures.Add(new SyncFailure { Path = folder.Name + "\\" + file.Name, Reason = reason });
        }

        private static async Task SyncFolderAsync(SyncFolder folder, StorageFolder root, SyncSummary summary, CancellationToken ct)
        {
            if (root == null)
            {
                summary.Failed++;
                summary.Warning = Loc.F("No se pudo acceder a la carpeta «{0}». Vuelve a elegirla.", folder.Name);
                return;
            }

            SetStatus(Loc.F("Sincronizando {0}…", folder.Name));

            string destId = await ResolveDestinationAsync(folder);
            var remoteCache = new Dictionary<string, Dictionary<string, Graph.RemoteFile>>();
            var dirIds = new Dictionary<string, string>();
            dirIds[""] = destId;

            StorageFileQueryResult query = root.CreateFileQueryWithOptions(DeepOptions());

            uint start = 0;
            int changes = 0;
            while (true)
            {
                IReadOnlyList<StorageFile> batch = await query.GetFilesAsync(start, 100);
                if (batch.Count == 0) break;
                start += (uint)batch.Count;

                foreach (StorageFile file in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_background && DateTime.UtcNow > _deadline) throw new TimeUpException();
                    _fileFraction = 0;
                    if (IsIgnored(file.Name))
                    {
                        summary.Skipped++;
                        Processed++;
                        Notify(false);
                        continue;
                    }

                    try
                    {
                        if (await ProcessFileAsync(folder, root, file, remoteCache, dirIds, summary, ct)) changes++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (GraphException ex)
                    {
                        // Sin sesión, sin espacio o sin permiso: no tiene sentido seguir
                        if (ex.StatusCode == 401 || ex.StatusCode == 403 || ex.StatusCode == 507) throw;
                        AddFailure(summary, folder, file, ex.Message);
                    }
                    catch (Exception ex)
                    {
                        AddFailure(summary, folder, file, ex.Message);
                    }

                    Processed++;
                    _fileFraction = 0;
                    Notify(false);

                    if (changes >= 25)
                    {
                        changes = 0;
                        SyncStore.SaveIndex();
                    }
                }
            }
        }

        private static bool IsIgnored(string name)
        {
            return name.StartsWith("~$") || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<string> ResolveDestinationAsync(SyncFolder folder)
        {
            string fallbackName = folder.Name;
            if (folder.Dest != "custom")
            {
                Graph.RemoteFile special = await Graph.GetSpecialFolderAsync(folder.Dest);
                if (special != null)
                {
                    if (folder.DestName != special.Name)
                    {
                        folder.DestName = special.Name;
                        SyncStore.Save();
                    }
                    return special.Id;
                }
                fallbackName = folder.Dest == "documents" ? "Documents" : folder.Dest == "music" ? "Music" : "Pictures";
            }
            return await Graph.EnsureFolderAsync(null, fallbackName);
        }

        private static async Task<bool> ProcessFileAsync(SyncFolder folder, StorageFolder root, StorageFile file,
            Dictionary<string, Dictionary<string, Graph.RemoteFile>> remoteCache, Dictionary<string, string> dirIds,
            SyncSummary summary, CancellationToken ct)
        {
            string relative = RelativePath(root, file);
            string dir = System.IO.Path.GetDirectoryName(relative) ?? "";

            Windows.Storage.FileProperties.BasicProperties properties = await file.GetBasicPropertiesAsync();
            long size = (long)properties.Size;
            string signature = size + "|" + properties.DateModified.UtcTicks;
            string key = folder.Id + "|" + relative;

            string known = SyncStore.IndexGet(key);
            if (known == signature)
            {
                summary.Skipped++;
                return false;
            }

            if (_background && size > BackgroundMaxBytes) return false;   // los archivos grandes se dejan para cuando la app esté abierta

            SetStatus(Loc.F("Subiendo {0} de {1}: {2}", Processed + 1, Math.Max(Total, Processed + 1), file.Name));

            string parentId = await EnsureDirectoryAsync(dir, remoteCache, dirIds);
            Dictionary<string, Graph.RemoteFile> remote = await GetRemoteAsync(parentId, remoteCache);
            string nameKey = file.Name.ToLowerInvariant();

            Graph.RemoteFile same;
            if (remote.TryGetValue(nameKey, out same) && !same.IsFolder && same.Size == size)
            {
                // Mismo nombre y tamaño: si OneDrive entrega la huella del archivo, se comprueba que sea realmente el mismo
                bool equal = string.IsNullOrEmpty(same.Sha1) || string.Equals(await Sha1Async(file), same.Sha1, StringComparison.OrdinalIgnoreCase);
                if (equal)
                {
                    SyncStore.IndexSet(key, signature);
                    summary.Skipped++;
                    return true;
                }
            }

            // Archivo nuevo: se busca en todo OneDrive (otras carpetas) uno igual por nombre, tamaño y huella
            if (known == null)
            {
                List<Graph.RemoteFile> others = null;
                try { others = await Graph.FindSameFilesAsync(file.Name, size); }
                catch (OperationCanceledException) { throw; }
                catch (GraphException ex) { if (ex.StatusCode == 401 || ex.StatusCode == 403) throw; }
                catch (Exception) { }

                if (others != null && others.Count > 0)
                {
                    string localHash = null;
                    bool duplicate = false;
                    foreach (Graph.RemoteFile other in others)
                    {
                        if (string.IsNullOrEmpty(other.Sha1)) { duplicate = true; break; }
                        if (localHash == null) localHash = await Sha1Async(file);
                        if (string.Equals(localHash, other.Sha1, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
                    }
                    if (duplicate)
                    {
                        SyncStore.IndexSet(key, signature);
                        summary.Skipped++;
                        return true;
                    }
                }
            }

            // Si ya lo habíamos subido y cambió, se reemplaza; si es otro archivo con el mismo nombre, se conserva el de OneDrive
            await Graph.UploadAsync(parentId, file, new Progress<double>(p => { _fileFraction = p; Notify(false); }), ct, known != null ? "replace" : "rename");

            remote[nameKey] = new Graph.RemoteFile { Name = file.Name, Size = size };
            SyncStore.IndexSet(key, signature);
            summary.Uploaded++;
            return true;
        }

        private static string RelativePath(StorageFolder root, StorageFile file)
        {
            string rootPath = root.Path;
            string path = file.Path;
            if (!string.IsNullOrEmpty(rootPath) && !string.IsNullOrEmpty(path) && path.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
            {
                return path.Substring(rootPath.Length).TrimStart('\\', '/');
            }
            return file.Name;
        }

        private static async Task<Dictionary<string, Graph.RemoteFile>> GetRemoteAsync(string parentId,
            Dictionary<string, Dictionary<string, Graph.RemoteFile>> remoteCache)
        {
            Dictionary<string, Graph.RemoteFile> list;
            if (!remoteCache.TryGetValue(parentId, out list))
            {
                list = await Graph.ListChildrenInfoAsync(parentId);
                remoteCache[parentId] = list;
            }
            return list;
        }

        private static async Task<string> EnsureDirectoryAsync(string dir,
            Dictionary<string, Dictionary<string, Graph.RemoteFile>> remoteCache, Dictionary<string, string> dirIds)
        {
            string id;
            if (dirIds.TryGetValue(dir, out id)) return id;

            int cut = dir.LastIndexOfAny(new[] { '\\', '/' });
            string parentDir = cut < 0 ? "" : dir.Substring(0, cut);
            string name = Graph.SafeName(cut < 0 ? dir : dir.Substring(cut + 1));

            string parentId = await EnsureDirectoryAsync(parentDir, remoteCache, dirIds);
            Dictionary<string, Graph.RemoteFile> siblings = await GetRemoteAsync(parentId, remoteCache);

            Graph.RemoteFile existing;
            if (siblings.TryGetValue(name.ToLowerInvariant(), out existing) && existing.IsFolder)
            {
                id = existing.Id;
            }
            else
            {
                DriveEntry created = await Graph.CreateFolderAsync(parentId, name);
                id = created.Id;
                siblings[name.ToLowerInvariant()] = new Graph.RemoteFile { Id = id, Name = created.Name, IsFolder = true };
                remoteCache[id] = new Dictionary<string, Graph.RemoteFile>();
            }

            dirIds[dir] = id;
            return id;
        }

        private static async Task<string> Sha1Async(StorageFile file)
        {
            using (IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read))
            {
                CryptographicHash hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha1).CreateHash();
                var buffer = new Windows.Storage.Streams.Buffer(1024 * 1024);
                while (true)
                {
                    await stream.ReadAsync(buffer, buffer.Capacity, InputStreamOptions.None);
                    if (buffer.Length == 0) break;
                    hash.Append(buffer);
                }
                return CryptographicBuffer.EncodeToHexString(hash.GetValueAndReset());
            }
        }
    }

    // Registro de la tarea en segundo plano (corre dentro de la propia app, sin declarar nada en el manifiesto)
    public static class SyncBackground
    {
        public const string TaskName = "Win10DriveSync";

        public static async Task UpdateRegistrationAsync()
        {
            try
            {
                bool wanted = SyncStore.Auto && SyncStore.Folders.Count > 0 && OneDriveAuth.IsSignedIn;

                BackgroundTaskRegistration existing = null;
                foreach (var pair in BackgroundTaskRegistration.AllTasks)
                {
                    if (pair.Value.Name == TaskName) existing = pair.Value as BackgroundTaskRegistration;
                }

                if (!wanted)
                {
                    if (existing != null) existing.Unregister(true);
                    return;
                }
                if (existing != null) return;

                BackgroundAccessStatus access = await BackgroundExecutionManager.RequestAccessAsync();
                if (access == BackgroundAccessStatus.DeniedByUser || access == BackgroundAccessStatus.DeniedBySystemPolicy) return;

                var builder = new BackgroundTaskBuilder { Name = TaskName };
                builder.SetTrigger(new TimeTrigger(15, false));
                builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
                builder.Register();
            }
            catch (Exception) { }
        }
    }
}
