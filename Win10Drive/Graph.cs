using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI.Xaml.Media.Imaging;

namespace Win10Drive
{
    // Error al hablar con OneDrive (StatusCode 0 = sin conexión; 401 = sesión caducada)
    public class GraphException : Exception
    {
        public int StatusCode { get; private set; }

        public GraphException(int statusCode) : base(Describe(statusCode))
        {
            StatusCode = statusCode;
        }

        private static string Describe(int code)
        {
            switch (code)
            {
                case 0: return Loc.T("No se pudo conectar con OneDrive. Revisa tu conexión.");
                case 401: return Loc.T("Tu sesión de OneDrive caducó. Inicia sesión de nuevo.");
                case 403: return Loc.T("OneDrive no permitió esta acción.");
                case 404: return Loc.T("No se encontró el elemento. Puede que ya se haya eliminado o movido.");
                case 409: return Loc.T("Ya existe un elemento con ese nombre.");
                case 423: return Loc.T("El elemento está bloqueado por otra aplicación.");
                case 429: return Loc.T("OneDrive recibió demasiadas solicitudes. Espera un momento y vuelve a intentar.");
                case 507: return Loc.T("No hay espacio suficiente en OneDrive.");
                default: return Loc.F("OneDrive respondió con el error {0}.", code);
            }
        }
    }

    public static class Graph
    {
        public class RemoteFile
        {
            public string Id;
            public string Name;
            public long Size;
            public string Sha1;
            public bool IsFolder;
        }

        private const string Base = "https://graph.microsoft.com/v1.0";
        private const string Select = "id,name,size,folder,file,lastModifiedDateTime";
        private const int ChunkSize = 10 * 327680;          // ~3,1 MB (debe ser múltiplo de 320 KB)
        private const long SimpleUploadLimit = 4000000;     // hasta ~4 MB se sube de una vez

        private static readonly char[] InvalidNameChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        private static readonly HttpClient Http = new HttpClient();

        public static string SafeName(string name)
        {
            return new string((name ?? "").Select(c => InvalidNameChars.Contains(c) ? '_' : c).ToArray());
        }

        private static string ItemPath(string id)
        {
            return id == null ? "/me/drive/root" : "/me/drive/items/" + id;
        }

        private static async Task<HttpRequestMessage> NewRequestAsync(HttpMethod method, string url)
        {
            string token = await OneDriveAuth.GetAccessTokenAsync();
            if (token == null)
            {
                // Sin sesión (caducada) o sin conexión para renovarla
                throw new GraphException(OneDriveAuth.IsSignedIn ? 0 : 401);
            }

            var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }

        private static string ShortUrl(string url)
        {
            string text = url.Replace(Base, "");
            int q = text.IndexOf('?');
            if (q > 0) text = text.Substring(0, q);
            return text.Length > 70 ? text.Substring(0, 70) + "…" : text;
        }

        private static async Task<JsonObject> SendAsync(HttpMethod method, string url, string jsonBody)
        {
            long started = Perf.Now;
            try
            {
                using (HttpRequestMessage request = await NewRequestAsync(method, url))
                {
                    Perf.Add("OneDrive: obtener token", Perf.Now - started);
                    if (jsonBody != null)
                    {
                        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    }

                    long sent = Perf.Now;
                    using (HttpResponseMessage response = await Http.SendAsync(request))
                    {
                        long answered = Perf.Now;
                        string text = await response.Content.ReadAsStringAsync();
                        Perf.Add("OneDrive: esperar respuesta", answered - sent);
                        Perf.Add("OneDrive: leer respuesta", Perf.Now - answered);
                        Perf.Mark("OneDrive " + method.Method + " " + ShortUrl(url) + " → " + (int)response.StatusCode + ", " + text.Length / 1024 + " KB", started);
                        if (!response.IsSuccessStatusCode)
                        {
                            throw new GraphException((int)response.StatusCode);
                        }

                        JsonObject json;
                        if (!string.IsNullOrEmpty(text) && JsonObject.TryParse(text, out json)) return json;
                        return null;
                    }
                }
            }
            catch (GraphException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new GraphException(0);
            }
        }

        // Lectura con reintentos: OneDrive a veces responde 500/502/503/504 o 429 (demasiadas peticiones) y al repetir funciona
        public static async Task<JsonObject> GetJsonAsync(string url)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await SendAsync(HttpMethod.Get, url, null);
                }
                catch (GraphException ex)
                {
                    bool temporary = ex.StatusCode == 429 || ex.StatusCode == 500 || ex.StatusCode == 502 || ex.StatusCode == 503 || ex.StatusCode == 504;
                    if (!temporary || attempt >= 3) throw;
                    await Task.Delay(800 * (attempt + 1));
                }
            }
        }

        private static DateTimeOffset ParseDate(string text)
        {
            DateTimeOffset date;
            if (!string.IsNullOrEmpty(text) &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                return date;
            }
            return DateTimeOffset.MinValue;
        }

        private static DriveEntry ParseEntry(JsonObject o)
        {
            string id = GraphJson.Str(o, "id");
            string name = GraphJson.Str(o, "name");
            if (id == null || name == null) return null;

            JsonObject folder = GraphJson.Obj(o, "folder");
            JsonObject file = GraphJson.Obj(o, "file");
            if (folder == null && file == null) return null;   // accesos directos y otros elementos raros

            var entry = new DriveEntry
            {
                Id = id,
                Name = name,
                Size = (long)GraphJson.Num(o, "size", 0),
                Modified = ParseDate(GraphJson.Str(o, "lastModifiedDateTime")),
                IsFolder = folder != null,
                ChildCount = folder != null ? (int)GraphJson.Num(folder, "childCount", 0) : 0,
                MimeType = GraphJson.Str(file, "mimeType")
            };
            entry.Classify();
            return entry;
        }

        private static async Task<List<DriveEntry>> ReadPagesAsync(string url, int maxItems)
        {
            var result = new List<DriveEntry>();
            while (url != null && result.Count < maxItems)
            {
                JsonObject page = await GetJsonAsync(url);
                JsonArray values = GraphJson.Arr(page, "value");
                if (values != null)
                {
                    foreach (IJsonValue value in values)
                    {
                        DriveEntry entry = ParseEntry(value.GetObject());
                        if (entry != null) result.Add(entry);
                    }
                }
                url = GraphJson.Str(page, "@odata.nextLink");
            }
            return result;
        }

        public static Task<List<DriveEntry>> ListChildrenAsync(string folderId)
        {
            return ReadPagesAsync(Base + ItemPath(folderId) + "/children?$top=200&$select=" + Select, int.MaxValue);
        }

        public static async Task<Dictionary<string, RemoteFile>> ListChildrenInfoAsync(string parentId)
        {
            var result = new Dictionary<string, RemoteFile>();
            string url = Base + ItemPath(parentId) + "/children?$top=200&$select=id,name,size,folder,file";
            while (url != null)
            {
                JsonObject page = await GetJsonAsync(url);
                JsonArray values = GraphJson.Arr(page, "value");
                if (values != null)
                {
                    foreach (IJsonValue value in values)
                    {
                        JsonObject o = value.GetObject();
                        string id = GraphJson.Str(o, "id");
                        string name = GraphJson.Str(o, "name");
                        if (id == null || name == null) continue;

                        JsonObject hashes = GraphJson.Obj(GraphJson.Obj(o, "file"), "hashes");
                        result[name.ToLowerInvariant()] = new RemoteFile
                        {
                            Id = id,
                            Name = name,
                            Size = (long)GraphJson.Num(o, "size", 0),
                            IsFolder = GraphJson.Obj(o, "folder") != null,
                            Sha1 = GraphJson.Str(hashes, "sha1Hash")
                        };
                    }
                }
                url = GraphJson.Str(page, "@odata.nextLink");
            }
            return result;
        }

        // Busca en todo OneDrive archivos con ese nombre y ese tamaño exactos (para no subir duplicados que ya están en otra carpeta)
        public static async Task<List<RemoteFile>> FindSameFilesAsync(string name, long size)
        {
            var result = new List<RemoteFile>();
            string query = Uri.EscapeDataString(name.Replace("'", "''"));
            JsonObject page = await GetJsonAsync(Base + "/me/drive/root/search(q='" + query + "')?$top=50&$select=id,name,size,folder,file");
            JsonArray values = GraphJson.Arr(page, "value");
            if (values == null) return result;
            foreach (IJsonValue value in values)
            {
                JsonObject o = value.GetObject();
                string found = GraphJson.Str(o, "name");
                if (found == null || GraphJson.Obj(o, "file") == null) continue;
                if (!string.Equals(found, name, StringComparison.OrdinalIgnoreCase)) continue;
                if ((long)GraphJson.Num(o, "size", 0) != size) continue;
                JsonObject hashes = GraphJson.Obj(GraphJson.Obj(o, "file"), "hashes");
                result.Add(new RemoteFile { Id = GraphJson.Str(o, "id"), Name = found, Size = size, Sha1 = GraphJson.Str(hashes, "sha1Hash") });
            }
            return result;
        }

        public static async Task<RemoteFile> GetSpecialFolderAsync(string special)
        {
            try
            {
                JsonObject json = await GetJsonAsync(Base + "/me/drive/special/" + special + "?$select=id,name");
                string id = GraphJson.Str(json, "id");
                if (id == null) return null;
                return new RemoteFile { Id = id, Name = GraphJson.Str(json, "name") ?? special, IsFolder = true };
            }
            catch (GraphException ex)
            {
                if (ex.StatusCode == 404) return null;
                throw;
            }
        }

        public static async Task<string> EnsureFolderAsync(string parentId, string name)
        {
            Dictionary<string, RemoteFile> children = await ListChildrenInfoAsync(parentId);
            RemoteFile existing;
            if (children.TryGetValue(SafeName(name).ToLowerInvariant(), out existing) && existing.IsFolder) return existing.Id;
            DriveEntry created = await CreateFolderAsync(parentId, SafeName(name));
            return created.Id;
        }

        public static Task<List<DriveEntry>> SearchAsync(string text)
        {
            string query = Uri.EscapeDataString(text.Replace("'", "''"));
            return ReadPagesAsync(Base + "/me/drive/root/search(q='" + query + "')?$top=100&$select=" + Select, 300);
        }

        public static async Task<long[]> GetQuotaAsync()
        {
            JsonObject json = await GetJsonAsync(Base + "/me/drive?$select=quota");
            JsonObject quota = GraphJson.Obj(json, "quota");
            if (quota == null) return null;

            long total = (long)GraphJson.Num(quota, "total", 0);
            long used = (long)GraphJson.Num(quota, "used", 0);
            long remaining = (long)GraphJson.Num(quota, "remaining", total - used);
            if (total <= 0) return null;
            return new[] { total, used, remaining };
        }

        // Todos los archivos de OneDrive (recorrido completo con "delta"): la búsqueda por nombre se corta en unos cientos de resultados
        private static List<DriveEntry> _allFiles;
        private static DateTime _allFilesAt = DateTime.MinValue;
        private static readonly SemaphoreSlim AllLock = new SemaphoreSlim(1, 1);

        public static void InvalidateAll()
        {
            _allFiles = null;
        }

        private static async Task<List<DriveEntry>> ListAllFilesAsync()
        {
            await AllLock.WaitAsync();
            try
            {
                if (_allFiles != null && DateTime.UtcNow - _allFilesAt < TimeSpan.FromMinutes(5)) return _allFiles;

                long started = Perf.Now;
                List<DriveEntry> all = await ReadPagesAsync(Base + "/me/drive/root/delta?$top=200&$select=" + Select, int.MaxValue);
                Perf.Mark("Recorrido completo de OneDrive: " + all.Count + " elementos", started);
                _allFiles = all;
                _allFilesAt = DateTime.UtcNow;
                return all;
            }
            finally
            {
                AllLock.Release();
            }
        }

        // Fotos, videos y documentos: recorre todo OneDrive; si eso falla, usa las búsquedas por extensión
        public static async Task<List<DriveEntry>> FindFilesAsync(string[] queries, Func<DriveEntry, bool> keep)
        {
            try
            {
                List<DriveEntry> all = await ListAllFilesAsync();
                var seen = new HashSet<string>();
                var result = new List<DriveEntry>();
                foreach (DriveEntry entry in all)
                {
                    if (!entry.IsFolder && keep(entry) && seen.Add(entry.Id)) result.Add(entry);
                }
                if (result.Count > 0) return result;
            }
            catch (GraphException ex) when (ex.StatusCode == 401)
            {
                throw;
            }
            catch (Exception) { }

            return await SearchManyAsync(queries, keep);
        }

        // Varias búsquedas a la vez; se queda solo con lo que cumple el filtro (sirve para Fotos y Documentos)
        public static async Task<List<DriveEntry>> SearchManyAsync(string[] queries, Func<DriveEntry, bool> keep)
        {
            // Máximo 3 búsquedas a la vez para no saturar a OneDrive (con muchas juntas daba error 500)
            var gate = new SemaphoreSlim(3, 3);
            Func<string, Task<List<DriveEntry>>> run = async q =>
            {
                await gate.WaitAsync();
                try { return await SearchAsync(q); }
                finally { gate.Release(); }
            };

            var tasks = queries.Select(q => run(q)).ToList();
            try { await Task.WhenAll(tasks); }
            catch (Exception) { }   // se revisa cada una abajo

            var seen = new HashSet<string>();
            var result = new List<DriveEntry>();
            Exception firstError = null;
            int worked = 0;
            foreach (Task<List<DriveEntry>> task in tasks)
            {
                if (task.IsFaulted || task.IsCanceled)
                {
                    if (firstError == null && task.Exception != null) firstError = task.Exception.InnerException;
                    continue;
                }
                worked++;
                foreach (DriveEntry entry in task.Result)
                {
                    if (!entry.IsFolder && keep(entry) && seen.Add(entry.Id)) result.Add(entry);
                }
            }

            // Solo es error si fallaron todas; si falló alguna suelta se muestra lo que sí llegó
            if (worked == 0 && firstError != null) throw firstError;
            return result;
        }

        public static async Task<byte[]> GetThumbnailBytesAsync(string id, string size)
        {
            try
            {
                using (HttpRequestMessage request = await NewRequestAsync(HttpMethod.Get,
                    Base + "/me/drive/items/" + id + "/thumbnails/0/" + size + "/content"))
                using (HttpResponseMessage response = await Http.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode) return null;
                    return await response.Content.ReadAsByteArrayAsync();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static async Task<BitmapImage> GetBitmapAsync(string id, string size, int decodeWidth)
        {
            try
            {
                byte[] bytes = await GetThumbnailBytesAsync(id, size);
                if (bytes == null || bytes.Length == 0) return null;
                return await ThumbnailStore.DecodeAsync(bytes, decodeWidth);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static async Task<byte[]> GetContentBytesAsync(string id)
        {
            try
            {
                using (HttpRequestMessage request = await NewRequestAsync(HttpMethod.Get, Base + "/me/drive/items/" + id + "/content"))
                using (HttpResponseMessage response = await Http.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode) return null;
                    return await response.Content.ReadAsByteArrayAsync();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static async Task<byte[]> GetProfilePhotoBytesAsync()
        {
            try
            {
                using (HttpRequestMessage request = await NewRequestAsync(HttpMethod.Get, Base + "/me/photo/$value"))
                using (HttpResponseMessage response = await Http.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode) return null;
                    return await response.Content.ReadAsByteArrayAsync();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static async Task<string> GetDownloadUrlAsync(string id)
        {
            JsonObject json = await GetJsonAsync(Base + "/me/drive/items/" + id); // sin $select: así sí incluye el enlace
            return GraphJson.Str(json, "@microsoft.graph.downloadUrl");
        }

        public static async Task DownloadAsync(DriveEntry entry, StorageFile target, IProgress<double> progress, CancellationToken ct)
        {
            try
            {
                using (HttpRequestMessage request = await NewRequestAsync(HttpMethod.Get, Base + "/me/drive/items/" + entry.Id + "/content"))
                using (HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    if (!response.IsSuccessStatusCode) throw new GraphException((int)response.StatusCode);

                    long total = response.Content.Headers.ContentLength ?? entry.Size;
                    using (Stream input = await response.Content.ReadAsStreamAsync())
                    using (Stream output = await target.OpenStreamForWriteAsync())
                    {
                        output.SetLength(0);
                        var buffer = new byte[81920];
                        long done = 0;
                        int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, read, ct);
                            done += read;
                            if (progress != null && total > 0) progress.Report(Math.Min(1.0, (double)done / total));
                        }
                        await output.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (GraphException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new GraphException(0);
            }
        }

        // Copia temporal en el teléfono: sirve para abrir con otra app y para compartir.
        // Si ya se bajó antes completa, se reutiliza.
        public static async Task<StorageFile> GetLocalCopyAsync(DriveEntry entry, IProgress<double> progress, CancellationToken ct)
        {
            StorageFolder root = await ApplicationData.Current.TemporaryFolder.CreateFolderAsync("files", CreationCollisionOption.OpenIfExists);
            StorageFolder folder = await root.CreateFolderAsync(SafeName(entry.Id), CreationCollisionOption.OpenIfExists);

            string name = SafeName(entry.Name);
            StorageFile existing = await folder.TryGetItemAsync(name) as StorageFile;
            if (existing != null)
            {
                var properties = await existing.GetBasicPropertiesAsync();
                if (entry.Size > 0 && (long)properties.Size == entry.Size) return existing;
            }

            StorageFile target = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            try
            {
                await DownloadAsync(entry, target, progress, ct);
            }
            catch (Exception)
            {
                try { await target.DeleteAsync(); } catch (Exception) { }
                throw;
            }
            return target;
        }

        public static async Task CleanTempAsync()
        {
            try
            {
                IStorageItem files = await ApplicationData.Current.TemporaryFolder.TryGetItemAsync("files");
                if (files != null) await files.DeleteAsync();
            }
            catch (Exception) { }
        }

        public static async Task<DriveEntry> CreateFolderAsync(string parentId, string name)
        {
            var body = new JsonObject();
            body["name"] = JsonValue.CreateStringValue(name);
            body["folder"] = new JsonObject();
            body["@microsoft.graph.conflictBehavior"] = JsonValue.CreateStringValue("rename");

            JsonObject json = await SendAsync(HttpMethod.Post, Base + ItemPath(parentId) + "/children", body.Stringify());
            DriveEntry entry = json != null ? ParseEntry(json) : null;
            if (entry == null) throw new GraphException(0);
            return entry;
        }

        public static async Task<string> RenameAsync(string id, string newName)
        {
            var body = new JsonObject();
            body["name"] = JsonValue.CreateStringValue(newName);

            JsonObject json = await SendAsync(new HttpMethod("PATCH"), Base + "/me/drive/items/" + id, body.Stringify());
            return GraphJson.Str(json, "name") ?? newName;
        }

        public static async Task<string> GetRootIdAsync()
        {
            JsonObject json = await GetJsonAsync(Base + "/me/drive/root?$select=id");
            string id = GraphJson.Str(json, "id");
            if (string.IsNullOrEmpty(id)) throw new GraphException(0);
            return id;
        }

        public static async Task MoveAsync(string id, string newParentId)
        {
            var reference = new JsonObject();
            reference["id"] = JsonValue.CreateStringValue(newParentId);

            var body = new JsonObject();
            body["parentReference"] = reference;
            body["@microsoft.graph.conflictBehavior"] = JsonValue.CreateStringValue("rename");

            await SendAsync(new HttpMethod("PATCH"), Base + "/me/drive/items/" + id, body.Stringify());
        }

        public static async Task DeleteAsync(string id)
        {
            try
            {
                await SendAsync(HttpMethod.Delete, Base + "/me/drive/items/" + id, null);
            }
            catch (GraphException ex)
            {
                if (ex.StatusCode == 404) return;   // ya no existía: se considera eliminado
                throw;
            }
        }

        public static async Task<string> CreateLinkAsync(string id)
        {
            var body = new JsonObject();
            body["type"] = JsonValue.CreateStringValue("view");
            body["scope"] = JsonValue.CreateStringValue("anonymous");

            JsonObject json = await SendAsync(HttpMethod.Post, Base + "/me/drive/items/" + id + "/createLink", body.Stringify());
            string url = GraphJson.Str(GraphJson.Obj(json, "link"), "webUrl");
            if (string.IsNullOrEmpty(url)) throw new GraphException(403);
            return url;
        }

        // Sube un archivo del teléfono a la carpeta (null = raíz). Si el nombre ya existe, OneDrive le pone otro.
        // conflict: "rename" (por defecto) conserva el que ya está en OneDrive; "replace" lo reemplaza
        public static async Task UploadAsync(string parentId, StorageFile file, IProgress<double> progress, CancellationToken ct, string conflict = "rename")
        {
            var properties = await file.GetBasicPropertiesAsync();
            long total = (long)properties.Size;
            string target = ItemPath(parentId) + ":/" + Uri.EscapeDataString(file.Name) + ":";

            try
            {
                if (total <= SimpleUploadLimit)
                {
                    using (Stream input = await file.OpenStreamForReadAsync())
                    using (HttpRequestMessage request = await NewRequestAsync(HttpMethod.Put,
                        Base + target + "/content?@microsoft.graph.conflictBehavior=" + conflict))
                    {
                        request.Content = new StreamContent(input);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                        using (HttpResponseMessage response = await Http.SendAsync(request, ct))
                        {
                            if (!response.IsSuccessStatusCode) throw new GraphException((int)response.StatusCode);
                        }
                    }
                    if (progress != null) progress.Report(1.0);
                    return;
                }

                var item = new JsonObject();
                item["@microsoft.graph.conflictBehavior"] = JsonValue.CreateStringValue(conflict);
                var body = new JsonObject();
                body["item"] = item;

                JsonObject session = await SendAsync(HttpMethod.Post, Base + target + "/createUploadSession", body.Stringify());
                string uploadUrl = GraphJson.Str(session, "uploadUrl");
                if (string.IsNullOrEmpty(uploadUrl)) throw new GraphException(0);

                try
                {
                    using (Stream input = await file.OpenStreamForReadAsync())
                    {
                        var buffer = new byte[ChunkSize];
                        long sent = 0;
                        while (sent < total)
                        {
                            int want = (int)Math.Min((long)ChunkSize, total - sent);
                            int read = 0;
                            while (read < want)
                            {
                                int n = await input.ReadAsync(buffer, read, want - read, ct);
                                if (n <= 0) break;
                                read += n;
                            }
                            if (read <= 0) throw new GraphException(0);

                            await PutChunkAsync(uploadUrl, buffer, read, sent, total, ct);
                            sent += read;
                            if (progress != null) progress.Report((double)sent / total);
                        }
                    }
                }
                catch (Exception)
                {
                    // Se cancela la sesión para que no queden restos en OneDrive
                    try
                    {
                        using (var cancel = new HttpRequestMessage(HttpMethod.Delete, uploadUrl))
                        {
                            await Http.SendAsync(cancel);
                        }
                    }
                    catch (Exception) { }
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (GraphException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new GraphException(0);
            }
        }

        private static async Task PutChunkAsync(string uploadUrl, byte[] buffer, int count, long start, long total, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl))
                    {
                        var content = new ByteArrayContent(buffer, 0, count);
                        content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + count - 1, total);
                        request.Content = content;

                        using (HttpResponseMessage response = await Http.SendAsync(request, ct))
                        {
                            int code = (int)response.StatusCode;
                            if (code == 200 || code == 201 || code == 202) return;
                            if (code < 500 || attempt >= 2) throw new GraphException(code);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (GraphException)
                {
                    throw;
                }
                catch (Exception)
                {
                    if (attempt >= 2) throw new GraphException(0);
                }

                await Task.Delay(1000 * (attempt + 1), ct);
            }
        }
    }
}
