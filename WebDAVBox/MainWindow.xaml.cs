using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;
using System.Net;
using Microsoft.Win32;
using WebDav;
using System.ComponentModel;
using System.Diagnostics;
using System.Collections.ObjectModel;

namespace WebDAVBox
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private WebDavClient _client;
        private Uri _baseUri;
        private string _currentPath = "/";

        // 窗體層級保留單一集合實例，避免每次重新整理都配置新的集合
        private readonly ObservableCollection<FileItemViewModel> _fileItems =   new ObservableCollection<FileItemViewModel>();

        public MainWindow()
        {
            InitializeComponent();

            // 初始化時綁定一次即可，後續只需更新 _fileItems 內容
            DgFiles.ItemsSource = _fileItems;

            // 訂閱 Loaded 事件，不要在建構子裡直接做網路請求
            this.Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // TODO Account setting
            string url = "";
            string user = "";
            string pass = "";

            try
            {
                _baseUri = new Uri(url.EndsWith("/") ? url : url + "/");

                var clientParams = new WebDavClientParams
                {
                    BaseAddress = _baseUri,
                    Credentials = new NetworkCredential(user, pass),
                    PreAuthenticate = true
                };

                _client = new WebDavClient(clientParams);

                // 1. 異步驗證連線（完全不會卡住 UI，也不會引起死鎖）
                TxtStatus.Text = "正在連線至 WebDAV 伺服器...";
                var response = await _client.Propfind("");

                if (response.IsSuccessful)
                {
                    _currentPath = "/";

                    // 2. 異步載入檔案清單（在 UI 執行緒直接 await）
                    await LoadDirectoryAsync(_currentPath);

                    // 3. 更新 UI 控制項（此處本身就是 UI 執行緒，不需要 Dispatcher）
                    BtnGoUp.IsEnabled = true;
                    BtnRefresh.IsEnabled = true;
                    BtnUpload.IsEnabled = true;
                    BtnDelete.IsEnabled = true;
                    BtnRename.IsEnabled = true;
                    BtnPreview.IsEnabled = true;
                    TxtStatus.Text = "連線成功";
                    GbServerSettings.Visibility = Visibility.Collapsed;

                    // 初始化树形目录
                    await InitFolderTreeAsync("/");
                }
                else
                {
                    TxtStatus.Text = $"連線失敗: {response.StatusCode}";
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"連線或讀取目錄時發生例外: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }


        // 1. 連線至 WebDAV 伺服器并初始化 WebDavClient
        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtServerUrl.Text.Trim();
            string user = TxtUsername.Text.Trim();
            string pass = TxtPassword.Password;

            if (string.IsNullOrEmpty(url))
            {
                MessageBox.Show("請輸入 WebDAV Server URL！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                TxtStatus.Text = "連線中...";
                BtnConnect.IsEnabled = false;

                // 初始化 WebDavClient Params
                var clientParams = new WebDavClientParams
                {
                    BaseAddress = _baseUri,
                    Credentials = new NetworkCredential(user, pass),  // 设置网络凭据
                    PreAuthenticate = true // 开启预认证（在首次请求时即附带认证信息，防止 401 交互失败）
                };

                // 2. 如果服务器不支持 PreAuthenticate 挑战，可手主动设置 Basic Authorization 标头
                // 3. 手動構建預設請求頭（以防部分 WebDAV 服務器未能觸發 Challenge 驗證）
                //var authBytes = Encoding.UTF8.GetBytes($"{user}:{pass}");
                //var base64Auth = Convert.ToBase64String(authBytes);
                //clientParams.DefaultRequestHeaders = new Dictionary<string, string>
                //{
                //    { "Authorization", $"Basic {base64Auth}" }
                //};

                _client = new WebDavClient(clientParams);

                var response = await _client.Propfind("");

                if (response.IsSuccessful)
                {
                    // 載入 WebDAV 檔案清單
                    _currentPath = "/";
                    await LoadDirectoryAsync(_currentPath);

                    BtnGoUp.IsEnabled = true;
                    BtnRefresh.IsEnabled = true;
                    BtnUpload.IsEnabled = true;
                    TxtStatus.Text = "連線成功";

                    // 💡 關鍵步驟：連接成功後，隱藏整個 GroupBox
                    GbServerSettings.Visibility = Visibility.Collapsed;
                }
                else
                {
                    MessageBox.Show($"連接失敗：{response.StatusCode} {response.Description}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    TxtStatus.Text = "連接失敗";
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"連線失敗: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "連線失敗";
            }
            finally
            {
                BtnConnect.IsEnabled = true;
            }
        }

        // 2. 異步載入指定目錄下的檔案清單 (使用 Propfind)
        private async Task LoadDirectoryAsync(string path)
        {
            try
            {
                TxtStatus.Text = $"正在載入: {path}";

                // 移除開頭的斜線，建立相對 Uri
                string relativePath = path.StartsWith("/") ? path.Substring(1) : path;

                // 發起 WebDAV Propfind 請求
                PropfindResponse response = await _client.Propfind(relativePath);

                if (!response.IsSuccessful)
                {
                    MessageBox.Show($"讀取目錄失敗 (HTTP {response.StatusCode}): {response.Description}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    TxtStatus.Text = "讀取失敗";
                    return;
                }

                var fileList = new List<FileItemViewModel>();

                // 解析回應中的 Resources
                foreach (WebDavResource resource in response.Resources)
                {
                    // WebDAV 會在第一個資源中返回當前請求的目錄本身，需予以過濾
                    string resourceUri = Uri.UnescapeDataString(resource.Uri);
                    string targetUri = Uri.UnescapeDataString(new Uri(_baseUri, relativePath).AbsolutePath);

                    if (resourceUri.TrimEnd('/') == targetUri.TrimEnd('/'))
                        continue;

                    // 提取檔案/資料夾名稱
                    string itemName = GetResourceName(resource);

                    fileList.Add(new FileItemViewModel
                    {
                        Name = itemName,
                        Path = resource.Uri,
                        IsDirectory = resource.IsCollection,
                        ContentLength = resource.ContentLength ?? 0,
                        LastModified = (resource.LastModifiedDate ?? DateTime.MinValue).ToString("yyyy/MM/dd HH:mm:ss")
                    });
                }

                // 資料夾排在前面，按名稱排序（原地排序，減少 LINQ 與 ToList 的額外記憶體配置）
                fileList.Sort((a, b) =>
                {
                    // true 排在 false 前面（資料夾優先）
                    int dirCompare = b.IsDirectory.CompareTo(a.IsDirectory);
                    if (dirCompare != 0) return dirCompare;

                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                });

                // 複用既有集合實例更新介面
                _fileItems.Clear();
                foreach (var item in fileList)
                {
                    _fileItems.Add(item);
                }

                _currentPath = path;
                //TxtCurrentPath.Text = _currentPath;
                TxtStatus.Text = $"已載入 {fileList.Count} 個項目";

                // 💡 ウィンドウの Title も一緒に更新！
                Title = $"💡當前路徑:  {path}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"讀取目錄時發生例外: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "讀取失敗";
            }
        }

        // 輔助方法：解析資源名稱
        private string GetResourceName(WebDavResource resource)
        {
            if (!string.IsNullOrEmpty(resource.DisplayName))
                return resource.DisplayName;

            string uriStr = Uri.UnescapeDataString(resource.Uri).TrimEnd('/');
            int lastSlash = uriStr.LastIndexOf('/');
            return lastSlash >= 0 ? uriStr.Substring(lastSlash + 1) : uriStr;
        }

        // 3. 雙擊進入資料夾
        private async void DgFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DgFiles.SelectedItem is FileItemViewModel selectedItem && selectedItem.IsDirectory)
            {
                // 取得相對路徑
                Uri itemUri = new Uri(_baseUri, selectedItem.Path);
                string relativePath = _baseUri.MakeRelativeUri(itemUri).ToString();

                if (!relativePath.StartsWith("/"))
                    relativePath = "/" + relativePath;

                await LoadDirectoryAsync(relativePath);
            }
        }

        // 4. 返回上一層目錄
        private async void BtnGoUp_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPath == "/" || string.IsNullOrEmpty(_currentPath))
                return;

            string trimmedPath = _currentPath.TrimEnd('/');
            int lastSlashIndex = trimmedPath.LastIndexOf('/');

            string parentPath = "/";
            if (lastSlashIndex > 0)
            {
                parentPath = trimmedPath.Substring(0, lastSlashIndex + 1);
            }

            await LoadDirectoryAsync(parentPath);
        }

        // 5. 重新整理當前目錄
        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await LoadDirectoryAsync(_currentPath);
        }

        #region  下載檔案
        // 7. 下載檔案 (使用 RawHttpGet)
        private async void BtnDownloadItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is FileItemViewModel item && !item.IsDirectory)
            {
                SaveFileDialog saveFileDialog = new SaveFileDialog
                {
                    FileName = item.Name
                };

                if (saveFileDialog.ShowDialog() == true)
                {
                    try
                    {
                        TxtStatus.Text = $"下載中: {item.Name}...";

                        // 轉換為相對路徑
                        Uri itemUri = new Uri(_baseUri, item.Path);
                        string relativePath = _baseUri.MakeRelativeUri(itemUri).ToString();

                        // 使用 GetRawFile 發起 GET 請求下載資源串流
                        WebDavStreamResponse response = await _client.GetRawFile(relativePath);

                        if (response.IsSuccessful)
                        {
                            using (Stream remoteStream = response.Stream)
                            using (FileStream localStream = File.Create(saveFileDialog.FileName))
                            {
                                await remoteStream.CopyToAsync(localStream);
                            }

                            MessageBox.Show("下載完成！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                            TxtStatus.Text = "下載完成";
                        }
                        else
                        {
                            MessageBox.Show($"下載失敗 (HTTP {response.StatusCode}): {response.Description}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                            TxtStatus.Text = "下載失敗";
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"下載過程發生錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                        TxtStatus.Text = "下載失敗";
                    }
                }
            }
        }
        #endregion

        #region  上傳檔案
        // 6. 上傳檔案 (使用 PutFile)
        private async void BtnUpload_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog openFileDialog = new OpenFileDialog
            {
                Multiselect = true // 順便開啟多選上傳支援
            };

            if (openFileDialog.ShowDialog() == true)
            {
                BtnUpload.IsEnabled = false;
                int successCount = 0;

                foreach (string fileName in openFileDialog.FileNames)
                {
                    bool success = await UploadSingleFileAsync(fileName);
                    if (success) successCount++;
                }

                MessageBox.Show($"上傳完成，成功上傳 {successCount} 個檔案！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                await LoadDirectoryAsync(_currentPath);
                BtnUpload.IsEnabled = true;
            }
        }
        #endregion


        #region  删除檔案
        // 删除檔案  
        private async void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            // DataGrid で選択されている項目を取得 (FileItem クラス名は実際の環境に合わせて変更してください)
            var selectedItem = DgFiles.SelectedItem as FileItemViewModel;  //  FileItem WebDavItemViewModel

            if (selectedItem == null)
            {
                MessageBox.Show("請先選擇要刪除的檔案或資料夾。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 削除の確認ダイアログ
            var result = MessageBox.Show($"確定要刪除 [{selectedItem.Name}] 嗎？", "確認刪除",
                                         MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            try
            {
                TxtStatus.Text = $"正在刪除 {selectedItem.Name}...";

                // WebDAV サーバーへの削除リクエスト (絶対パスまたは相対パスを指定)
                string targetPath = selectedItem.Path; // 例: "/folder/file.txt"
                var response = await _client.Delete(targetPath);

                if (response.IsSuccessful)
                {
                    TxtStatus.Text = "刪除成功";
                    // ディレクトリ一覧を再読み込みして最新状態にする
                    await LoadDirectoryAsync(_currentPath);
                }
                else
                {
                    TxtStatus.Text = $"刪除失敗: {response.StatusCode}";
                    MessageBox.Show($"刪除失敗，錯誤碼: {response.StatusCode}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"刪除時發生例外: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        #endregion


        #region  重命名檔案
        // 重命名檔案 / 資料夾（WebDAV 本質為 MOVE）
        private async void BtnRename_Click(object sender, RoutedEventArgs e)
        {
            FileItemViewModel selectedItem = DgFiles.SelectedItem as FileItemViewModel;

            if (selectedItem == null)
            {
                MessageBox.Show("請先選擇要重新命名的檔案或資料夾。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 取得輸入的新名稱（可替換為你專案中自訂的輸入視窗 / Dialog）
            string newName = PromptNewName(selectedItem.Name);
            if (string.IsNullOrWhiteSpace(newName) || newName == selectedItem.Name)
            {
                return;
            }

            // 簡單防呆：避免輸入包含路徑分隔符號
            if (newName.Contains("/") || newName.Contains("\\"))
            {
                MessageBox.Show("新名稱不可包含 '/' 或 '\\'。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                TxtStatus.Text = $"正在重新命名 {selectedItem.Name}...";

                string sourcePath = selectedItem.Path; // 例: "/folder/old.txt" 或 "/folder/sub/"

                string directoryPath = Path.GetDirectoryName(sourcePath);
                string destinationPath = CombineRemotePath(directoryPath, newName, selectedItem.IsDirectory);

                // 依你使用的 WebDAV 用戶端套件調整參數（例如 WebDav.Client 的 Move）
                var moveParams = new WebDav.MoveParameters
                {
                    Overwrite = false // 避免意外覆蓋已存在的同名檔案
                };
                var response = await _client.Move(sourcePath, destinationPath, moveParams);

                if (response.IsSuccessful)
                {
                    TxtStatus.Text = "重新命名成功";
                    await LoadDirectoryAsync(_currentPath);
                }
                else
                {
                    TxtStatus.Text = $"重新命名失敗: {response.StatusCode}";
                    MessageBox.Show($"重新命名失敗，錯誤碼: {response.StatusCode}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "重新命名發生例外";
                MessageBox.Show($"重新命名時發生例外: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static string PromptNewName(string currentName)
        {
            // 若專案有引用 Microsoft.VisualBasic，可用 Interaction.InputBox；
            // 否則建議建立一個簡單的 WPF Window 輸入對話框並回傳字串。
            var dialog = new Window
            {
                Title = "重新命名",
                Width = 360,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Application.Current?.MainWindow,
                ResizeMode = ResizeMode.NoResize
            };

            var panel = new StackPanel { Margin = new Thickness(12) };
            var textBox = new TextBox { Text = currentName, Margin = new Thickness(0, 0, 0, 12) };
            textBox.SelectAll();

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var okBtn = new Button { Content = "確定", Width = 75, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var cancelBtn = new Button { Content = "取消", Width = 75, IsCancel = true };

            okBtn.Click += (s, args) => { dialog.DialogResult = true; };
            cancelBtn.Click += (s, args) => { dialog.DialogResult = false; };

            btnPanel.Children.Add(okBtn);
            btnPanel.Children.Add(cancelBtn);
            panel.Children.Add(textBox);
            panel.Children.Add(btnPanel);
            dialog.Content = panel;

            return dialog.ShowDialog() == true ? textBox.Text.Trim() : null;
        }
        #endregion


        #region 預覽檔案
        // 預覽檔案（下載至暫存目錄後，使用系統預設程式開啟）
        private async void BtnPreview_Click(object sender, RoutedEventArgs e)
        {
            // DataGrid で選択されている項目を取得 (FileItem クラス名は実際の環境に合わせて変更してください)
            if (DgFiles.SelectedItem is FileItemViewModel item && !item.IsDirectory)
            {
                try
                {
                    TxtStatus.Text = $"準備預覽: {item.Name}...";

                    // 轉換為相對路徑（與下載邏輯一致）
                    Uri itemUri = new Uri(_baseUri, item.Path);
                    string relativePath = _baseUri.MakeRelativeUri(itemUri).ToString();

                    // 發起 GET 請求取得遠端檔案串流
                    WebDavStreamResponse response = await _client.GetRawFile(relativePath);

                    if (response.IsSuccessful)
                    {
                        // 建立專屬暫存子資料夾，避免檔名衝突或難以清理
                        string tempDir = Path.Combine(Path.GetTempPath(), "WebDAVDesk_Preview");
                        Directory.CreateDirectory(tempDir);

                        // 加上 Guid 前綴避免同名檔案被覆蓋或鎖定衝突
                        string safeFileName = Path.GetFileName(item.Name);
                        string tempFilePath = Path.Combine(tempDir, $"{Guid.NewGuid():N}_{safeFileName}");

                        using (Stream remoteStream = response.Stream)
                        using (FileStream localStream = File.Create(tempFilePath))
                        {
                            await remoteStream.CopyToAsync(localStream);
                        }

                        // 使用系統預設應用程式開啟檔案
                        var psi = new ProcessStartInfo
                        {
                            FileName = tempFilePath,
                            UseShellExecute = true // 必須為 true 才能依副檔名呼叫預設程式
                        };
                        Process.Start(psi);

                        TxtStatus.Text = $"已開啟預覽: {item.Name}";
                    }
                    else
                    {
                        MessageBox.Show(
                            $"預覽失敗 (HTTP {response.StatusCode}): {response.Description}",
                            "錯誤",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                        TxtStatus.Text = "預覽失敗";
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"預覽過程發生錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    TxtStatus.Text = "預覽失敗";
                }
            }
        }
        #endregion



        #region 拖放上傳功能 (Drag & Drop)
        // 1. 當鼠標拖著檔案移入 DataGrid 區域時觸發
        private void DgFiles_DragOver(object sender, DragEventArgs e)
        {
            // 檢查拖放的內容是否包含檔案/資料夾路徑
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy; // 顯示複製/加號游標
            }
            else
            {
                e.Effects = DragDropEffects.None; // 顯示禁止游標
            }
            e.Handled = true; // 阻止事件繼續冒泡
        }

        // 2. 當使用者放開鼠標（Drop）時觸發
        private async void DgFiles_Drop(object sender, DragEventArgs e)
        {
            // 確保已建立 WebDAV 連線
            if (_client == null)
            {
                MessageBox.Show("請先建立 WebDAV 伺服器連線！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                // 獲取所有拖入的檔案或資料夾完整路徑陣列
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);

                if (files == null || files.Length == 0)
                    return;

                int successCount = 0;
                int failCount = 0;

                try
                {
                    BtnUpload.IsEnabled = false;

                    foreach (string fileOrFolderPath in files)
                    {
                        // 如果是檔案直接上傳
                        if (File.Exists(fileOrFolderPath))
                        {
                            bool success = await UploadSingleFileAsync(fileOrFolderPath);
                            if (success) successCount++; else failCount++;
                        }
                        // 如果是資料夾，可以遞迴上傳（以下示範簡單跳過或提示，也可自行擴充遞迴上傳）
                        else if (Directory.Exists(fileOrFolderPath))
                        {
                            //MessageBox.Show($"目前暫不支援直接拖入資料夾：{Path.GetFileName(fileOrFolderPath)}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                            var (folderSuccess, folderFail) = await UploadFolderAsync(fileOrFolderPath, _currentPath);
                            successCount += folderSuccess;
                            failCount += folderFail;
                        }
                    }

                    // 拖放完成後重新整理目錄
                    await LoadDirectoryAsync(_currentPath);

                    TxtStatus.Text = $"拖放上傳完成：成功 {successCount} 個，失敗 {failCount} 個";
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"拖放上傳過程發生例外: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    BtnUpload.IsEnabled = true;
                }
            }
        }

        // 3. 封裝單檔案上傳的核心方法
        private async Task<bool> UploadSingleFileAsync(string localFilePath)
        {
            string fileName = Path.GetFileName(localFilePath);
            try
            {
                TxtStatus.Text = $"正在上傳: {fileName}...";

                string destRelativePath = _currentPath.TrimStart('/');
                if (!destRelativePath.EndsWith("/") && !string.IsNullOrEmpty(destRelativePath))
                    destRelativePath += "/";

                destRelativePath += fileName;

                using (FileStream fileStream = File.OpenRead(localFilePath))
                {
                    // 調用 WebDav.Client 的 PutFile API
                    WebDavResponse response = await _client.PutFile(destRelativePath, fileStream);
                    return response.IsSuccessful;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"上傳檔案 {fileName} 失敗: {ex.Message}");
                return false;
            }
        }
        #endregion



        /// <summary>
        /// 遞迴上傳本地資料夾及其所有子內容至 WebDAV 伺服器
        /// </summary>
        /// <param name="localFolderPath">本地資料夾完整路徑 (例如: C:\Users\Test\MyFolder)</param>
        /// <param name="targetRemoteParentPath">遠端目標父目錄路徑 (例如: / 或 /Documents/)</param>
        private async Task<(int success, int fail)> UploadFolderAsync(string localFolderPath, string targetRemoteParentPath)
        {
            int successCount = 0;
            int failCount = 0;

            try
            {
                string folderName = Path.GetFileName(localFolderPath);

                // 1. 組合該資料夾在 WebDAV 上的遠端相對路徑 (確保以 '/' 結尾)
                string remoteFolderPath = CombineRemotePath(targetRemoteParentPath, folderName) + "/";

                TxtStatus.Text = $"正在建立遠端目錄: {remoteFolderPath}...";

                // 2. 在 WebDAV 上建立目錄 (Mkcol)
                // 註：若目錄已存在，WebDAV Mkcol 通常會回傳 405 (Method Not Allowed) 或成功，可靈活處置
                WebDavResponse mkcolResponse = await _client.Mkcol(remoteFolderPath.TrimStart('/'));

                // 3. 上傳當前資料夾下的所有檔案
                string[] files = Directory.GetFiles(localFolderPath);
                foreach (string filePath in files)
                {
                    bool isUploaded = await UploadSingleFileToPathAsync(filePath, remoteFolderPath);
                    if (isUploaded) successCount++; else failCount++;
                }

                // 4. 遞迴處理所有子資料夾
                string[] subDirectories = Directory.GetDirectories(localFolderPath);
                foreach (string subDirPath in subDirectories)
                {
                    var (subSuccess, subFail) = await UploadFolderAsync(subDirPath, remoteFolderPath);
                    successCount += subSuccess;
                    failCount += subFail;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"上傳資料夾 {localFolderPath} 失敗: {ex.Message}");
                failCount++;
            }

            return (successCount, failCount);
        }

        /// <summary>
        /// 支援指定自訂遠端目標目錄的單檔案上傳方法
        /// </summary>
        private async Task<bool> UploadSingleFileToPathAsync(string localFilePath, string remoteTargetDirectoryPath)
        {
            string fileName = Path.GetFileName(localFilePath);
            try
            {
                TxtStatus.Text = $"正在上傳: {fileName}...";

                // 組合完整的遠端檔案路徑
                string remoteFilePath = CombineRemotePath(remoteTargetDirectoryPath, fileName);

                using (FileStream fileStream = File.OpenRead(localFilePath))
                {
                    WebDavResponse response = await _client.PutFile(remoteFilePath.TrimStart('/'), fileStream);
                    return response.IsSuccessful;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"上傳檔案 {fileName} 失敗: {ex.Message}");
                return false;
            }
        }


        /// <summary>
        /// 安全拼接 WebDAV URL 路徑: 組合完整的遠端檔案路徑
        /// </summary>
        /// <param name="directoryPath">父目錄路徑（如 "/folder"）</param>
        /// <param name="targetName">目標檔案或資料夾名稱（如 "new.txt" 或 "subFolder"）</param>
        /// <param name="isDirectory">目標是否為資料夾；若為 true 且來源路徑帶結尾 '/'，則保留結尾 '/'</param>
        private static string CombineRemotePath(string directoryPath, string targetName, bool isDirectory = false)
        {
            string destinationPath;

            if (string.IsNullOrEmpty(directoryPath))
            {
                destinationPath = "/" + targetName;
            }
            else
            {
                // 将反斜杠 '\' 替换为正斜杠 '/'
                string normalizedDirectoryPath = directoryPath.Replace('\\', '/');

                if (isDirectory)
                {
                    string trimmed = normalizedDirectoryPath.TrimEnd('/');
                    int lastSlashIndex = trimmed.LastIndexOf('/');
                    string parentDir = lastSlashIndex >= 0 ? trimmed.Substring(0, lastSlashIndex + 1) : "/";
                    destinationPath = parentDir + targetName;
                }
                else
                {
                    destinationPath = normalizedDirectoryPath.TrimEnd('/') + "/" + targetName;
                }
            }
            return destinationPath;
        }

        #region shortcut

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F2)
            {
                if (BtnRename.IsEnabled && DgFiles.SelectedItem != null)
                {
                    e.Handled = true;
                    BtnRename_Click(BtnRename, new RoutedEventArgs());
                }
            }
        }

        #endregion




        #region 左側遠端資料夾樹

        /// <summary>
        /// 初始化左側遠端資料夾樹形結構，預設從根目錄 "/" 開始查詢
        /// </summary>
        /// <param name="rootPath">父節點</param>
        private async Task InitFolderTreeAsync(string rootPath = "/")
        {
            // 建立代表根目錄的暫存節點物件（僅用於查詢第一層子資料夾，不直接顯示於樹狀頂層）
            var rootNode = new FolderNodeViewModel
            {
                Name = "/",
                Path = rootPath
            };

            // 舊方式：將 "/" 根節點本身作為樹狀結構的頂層項目並載入其子節點
            //TvFolders.ItemsSource = new ObservableCollection<FolderNodeViewModel> { rootNode };
            //await LoadSubFoldersAsync(rootNode);

            // 查詢並填入根目錄底下的第一層子資料夾至 rootNode.Children
            await LoadSubFoldersAsync(rootNode);

            // 將第一層子資料夾集合直接綁定至 TreeView，使樹狀選單從第一層子目錄開始展示
            TvFolders.ItemsSource = rootNode.Children;
        }


        /// <summary>
        /// 延遲載入指定資料夾節點的下一層子資料夾，並填入其 Children 集合。
        /// </summary>
        /// <param name="parentNode">要載入子資料夾的父節點。</param>
        private async Task LoadSubFoldersAsync(FolderNodeViewModel parentNode)
        {
            // 若父節點為空、已載入過或 WebDAV 用戶端尚未初始化，則直接略過以避免重複查詢
            if (parentNode == null || parentNode.IsLoaded || _client == null) return;

            // 移除開頭斜線，轉換為 WebDAV PROPFIND 所需的相對路徑
            string itemPath = parentNode.Path.TrimStart('/');

            // 查詢目標路徑下的資源清單
            var propfindResult = await _client.Propfind(itemPath);
            if (!propfindResult.IsSuccessful) return;

            // 先收集到暫存清單，排序後再填入 ObservableCollection
            var subFolders = new List<FolderNodeViewModel>();

            // 迴圈外預先計算父節點名稱，避免每次迭代重複切割字串
            string normalizedParent = parentNode.Path.TrimEnd('/').Split('/').LastOrDefault();

            foreach (var res in propfindResult.Resources)
            {
                // 僅處理資料夾（集合），略過一般檔案
                if (!res.IsCollection) continue;

                // 解碼 URI 並換算為相對於基底路徑的相對路徑
                string decodedPath = Uri.UnescapeDataString(res.Uri);
                Uri targetUri = new Uri(_baseUri, decodedPath);
                string relativePath = _baseUri.MakeRelativeUri(targetUri).ToString();

                // 擷取子資料夾名稱，若為空字串則略過
                string folderName = relativePath.TrimEnd('/').Split('/').LastOrDefault();
                if (string.IsNullOrEmpty(folderName)) continue;

                // 排除父資料夾自身，避免重複加入
                if (string.Equals(folderName, normalizedParent, StringComparison.OrdinalIgnoreCase))
                    continue;

                // 建立子資料夾節點並加入父節點的 Children 集合
                subFolders.Add(new FolderNodeViewModel
                {
                    Name = folderName,
                    Path = relativePath
                });
            }

            // 依資料夾名稱不分大小寫升序排列（若需降序可改用 OrderByDescending）
            //var sortedFolders = subFolders
            //    .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            //    .ToList();

            // 原地排序，依資料夾名稱不分大小寫升序排列  減少 LINQ 排序與 ToList 的額外記憶體配置
            subFolders.Sort((a, b) =>
                string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));


            // 清空舊有子節點並依排序結果加入
            parentNode.Children.Clear();
            foreach (var folder in subFolders)
            {
                parentNode.Children.Add(folder);
            }

            // 標記此節點已完成子資料夾載入
            parentNode.IsLoaded = true;
        }

        // 當左側資料夾樹選取節點變更時觸發，同步展開子目錄並重新整理右側檔案列表
        private async void TvFolders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (e.NewValue is FolderNodeViewModel selectedFolder)
            {
                // 延遲載入目前選取資料夾的第一層子目錄
                await LoadSubFoldersAsync(selectedFolder);

                // 更新目前所在路徑，並重新整理右側 DataGrid 檔案列表
                _currentPath = selectedFolder.Path;
                await RefreshFileListAsync(_currentPath);
            }
        }

        /// <summary>
        /// 非同步載入指定遠端目錄的檔案與資料夾清單，並更新右側 DataGrid、視窗標題與狀態列。
        /// </summary>
        /// <param name="targetPath">目標遠端路徑（例如 "/folder/" 或相對路徑）。</param>
        private async Task RefreshFileListAsync(string targetPath)
        {
            // 根路徑 "/" 直接略過不刷新
            if ("/".Equals(targetPath)) return;

            try
            {
                // 更新狀態列提示正在載入目標目錄
                TxtStatus.Text = $"載入中: {targetPath}...";

                // 移除開頭的斜線，轉為 WebDAV 用戶端所需的相對路徑
                string relativePath = targetPath.TrimStart('/');

                // 透過 PROPFIND 取得目標目錄下的資源清單
                var propfindResult = await _client.Propfind(relativePath);
                if (!propfindResult.IsSuccessful)
                {
                    MessageBox.Show(
                        $"讀取目錄失敗 (HTTP {propfindResult.StatusCode}): {propfindResult.Description}",
                        "錯誤",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    TxtStatus.Text = "讀取目錄失敗";
                    return;
                }

                var items = new List<FileItemViewModel>();

                foreach (var res in propfindResult.Resources)
                {
                    // 解碼 URI 並換算為相對於 _baseUri 的路徑
                    string decodedUri = Uri.UnescapeDataString(res.Uri);
                    Uri itemUri = new Uri(_baseUri, decodedUri);
                    string itemRelativePath = _baseUri.MakeRelativeUri(itemUri).ToString();

                    // 排除目標資料夾本身，只保留直屬子項目
                    if (string.Equals(itemRelativePath, targetPath.TrimStart('/'), StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 擷取檔案或資料夾名稱，空名稱則略過
                    string name = itemRelativePath.TrimEnd('/').Split('/').LastOrDefault();
                    if (string.IsNullOrEmpty(name)) continue;

                    string lastModified = (res.LastModifiedDate ?? DateTime.MinValue).ToString("yyyy/MM/dd HH:mm:ss");

                    // 建立列表項目 ViewModel（資料夾大小固定為 0）
                    items.Add(new FileItemViewModel
                    {
                        Name = name,
                        Path = itemRelativePath,
                        LastModified = lastModified,
                        IsDirectory = res.IsCollection,
                        ContentLength = res.IsCollection ? 0 : (res.ContentLength ?? 0)
                    });
                }

                // 資料夾優先排序，同類型再依名稱不分大小寫排序後綁定至 DataGrid
                items.Sort((x, y) =>
                {
                    int dirCompare = y.IsDirectory.CompareTo(x.IsDirectory);
                    if (dirCompare != 0) return dirCompare;

                    return string.Compare(x.Name, y.Name, StringComparison.CurrentCultureIgnoreCase);
                });

                // 複用既有集合實例更新介面
                _fileItems.Clear();
                foreach (var item in items)
                {
                    _fileItems.Add(item);
                }

                // 記錄目前所在路徑並同步更新視窗標題與狀態列
                _currentPath = targetPath;
                // 💡 ウィンドウの Title も一緒に更新！
                Title = $"💡當前路徑:  {_currentPath}";
                TxtStatus.Text = $"目前路徑: {_currentPath}（共 {items.Count} 項）";
            }
            catch (Exception ex)
            {
                // 捕捉網路或解析例外並提示錯誤訊息
                MessageBox.Show($"重新整理列表時發生錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "載入發生錯誤";
            }
        }

        #endregion

    }

    // 資料夾節點 ViewModel
    public class FolderNodeViewModel
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public bool IsLoaded { get; set; }

        private ObservableCollection<FolderNodeViewModel> _children;

        public ObservableCollection<FolderNodeViewModel> Children
        {
            get => _children ??= new ObservableCollection<FolderNodeViewModel>();
            set => _children = value;
        }
    }


    // ViewModel 擴充模型
    public class FileItemViewModel : INotifyPropertyChanged
    {
        // リソース名 (例: "documents", "report.pdf")
        public string Name { get; set; }

        // パス (例: "/documents/report.pdf")
        public string Path { get; set; }

        // フォルダかどうか
        public bool IsDirectory { get; set; }

        // アイコン表示用 (例: 📁 または 📄)
        public string TypeDisplay => IsDirectory ? "📁 資料夾" : "📄 檔案";

        // サイズ (バイトまたは整形済み文字列)
        public long? ContentLength { get; set; }

        // 最終更新日時
        public string LastModified { get; set; }

        // フォルダでなければ Visibility.Visible を返すプロパティを追加
        public Visibility DownloadButtonVisibility => IsDirectory ? Visibility.Collapsed : Visibility.Visible;


        // --- INotifyPropertyChanged の実装 ---
        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

}