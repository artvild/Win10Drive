using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace Win10Drive
{
    // Pantalla que aparece cuando otra app comparte archivos con Win10Drive: se elige la carpeta y se suben
    public sealed partial class ShareTargetPage : Page
    {
        private sealed class FolderItem
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Glyph { get; set; }
            public bool IsUp { get; set; }
        }

        private ShareOperation _operation;
        private readonly List<StorageFile> _files = new List<StorageFile>();
        private readonly List<KeyValuePair<string, string>> _path = new List<KeyValuePair<string, string>>();   // id, nombre
        private CancellationTokenSource _cts;
        private bool _uploading;
        private int _ticket;

        public ShareTargetPage()
        {
            this.InitializeComponent();

            TitleBlock.Text = Loc.T("Subir a OneDrive");
            HintText.Text = Loc.T("Elige la carpeta de destino");
            UploadHereButton.Content = Loc.T("Subir aquí");
            CancelButton.Content = Loc.T("Cancelar");
        }

        private string CurrentId
        {
            get { return _path.Count == 0 ? null : _path[_path.Count - 1].Key; }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _operation = e.Parameter as ShareOperation;
            if (_operation == null)
            {
                ShowMessage(Loc.T("No hay archivos para subir."), false);
                return;
            }

            try
            {
                var items = await _operation.Data.GetStorageItemsAsync();
                foreach (IStorageItem item in items)
                {
                    var file = item as StorageFile;
                    if (file != null) _files.Add(file);
                }
                _operation.ReportDataRetrieved();
            }
            catch (Exception) { }

            if (_files.Count == 0)
            {
                ShowMessage(Loc.T("No hay archivos para subir."), false);
                return;
            }

            FilesText.Text = _files.Count == 1 ? _files[0].Name : Loc.F("{0} archivos para subir", _files.Count);

            if (!OneDriveAuth.IsSignedIn)
            {
                ShowMessage(Loc.T("Abre Win10Drive e inicia sesión antes de subir archivos."), false);
                return;
            }

            await LoadFoldersAsync();
        }

        private void ShowMessage(string text, bool canUpload)
        {
            MessageText.Text = text;
            MessageText.Visibility = Visibility.Visible;
            FolderList.Visibility = Visibility.Collapsed;
            UploadHereButton.IsEnabled = canUpload;
        }

        private async Task LoadFoldersAsync()
        {
            int ticket = ++_ticket;
            MessageText.Visibility = Visibility.Collapsed;
            FolderList.Visibility = Visibility.Visible;
            FolderList.ItemsSource = null;
            Ring.IsActive = true;
            Ring.Visibility = Visibility.Visible;
            UploadHereButton.IsEnabled = false;

            PathText.Text = string.Join(" › ", new[] { "OneDrive" }.Concat(_path.Select(p => p.Value)));

            try
            {
                List<DriveEntry> entries = await Graph.ListChildrenAsync(CurrentId);
                if (ticket != _ticket) return;

                var list = new List<FolderItem>();
                if (_path.Count > 0)
                {
                    list.Add(new FolderItem { Name = Loc.T("Carpeta anterior"), Glyph = "\uE72B", IsUp = true });
                }
                foreach (DriveEntry folder in entries.Where(x => x.IsFolder).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    list.Add(new FolderItem { Id = folder.Id, Name = folder.Name, Glyph = "\uE8B7" });
                }

                FolderList.ItemsSource = list;
                UploadHereButton.IsEnabled = true;
            }
            catch (GraphException ex)
            {
                if (ticket != _ticket) return;
                ShowMessage(ex.Message, false);
            }
            catch (Exception)
            {
                if (ticket != _ticket) return;
                ShowMessage(Loc.T("No se pudo conectar con OneDrive. Revisa tu conexión."), false);
            }
            finally
            {
                if (ticket == _ticket)
                {
                    Ring.IsActive = false;
                    Ring.Visibility = Visibility.Collapsed;
                }
            }
        }

        private async void FolderList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_uploading) return;

            var item = e.ClickedItem as FolderItem;
            if (item == null) return;

            if (item.IsUp) _path.RemoveAt(_path.Count - 1);
            else _path.Add(new KeyValuePair<string, string>(item.Id, item.Name));

            await LoadFoldersAsync();
        }

        private async void UploadHere_Click(object sender, RoutedEventArgs e)
        {
            if (_uploading || _files.Count == 0) return;

            _uploading = true;
            _cts = new CancellationTokenSource();
            UploadHereButton.IsEnabled = false;
            FolderList.IsEnabled = false;
            ProgressPanel.Visibility = Visibility.Visible;

            string folderId = CurrentId;
            int uploaded = 0;
            string error = null;
            try
            {
                for (int i = 0; i < _files.Count; i++)
                {
                    ProgressBar.Value = 0;
                    ProgressText.Text = _files.Count == 1
                        ? Loc.F("Subiendo {0}…", _files[i].Name)
                        : Loc.F("Subiendo {0} de {1}: {2}", i + 1, _files.Count, _files[i].Name);

                    await Graph.UploadAsync(folderId, _files[i], new Progress<double>(v => ProgressBar.Value = v), _cts.Token);
                    uploaded++;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (GraphException ex)
            {
                error = ex.Message;
            }
            catch (Exception)
            {
                error = Loc.T("No se pudo leer el archivo que se iba a subir.");
            }

            _uploading = false;
            ProgressPanel.Visibility = Visibility.Collapsed;
            FolderList.IsEnabled = true;
            UploadHereButton.IsEnabled = true;

            if (error != null)
            {
                await FileOps.MessageAsync(error, Loc.T("No se pudo subir"));
                return;
            }

            if (uploaded == _files.Count)
            {
                FileOps.ShowToast(Loc.T("Subida completada"), uploaded == 1 ? _files[0].Name : Loc.F("{0} archivos subidos", uploaded));
                Finish();
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (_uploading && _cts != null) _cts.Cancel();
            Finish();
        }

        private void Finish()
        {
            try { if (_operation != null) _operation.ReportCompleted(); }
            catch (Exception) { }
        }
    }
}
