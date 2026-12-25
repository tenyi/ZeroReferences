namespace ZeroReferences
{
    /// <summary>
    /// 主視窗類別，提供選擇解決方案檔案及觸發參照檢查的功能。
    /// 此視窗是應用程式的核心 UI，負責與使用者互動並展示分析結果。
    /// </summary>
    public partial class MainForm : Form
    {
        /// <summary>
        /// 存取層級篩選器：顯示全部方法。
        /// </summary>
        private const string AccessibilityFilterAll = "全部";

        /// <summary>
        /// 存取層級篩選器：只顯示 public 方法。
        /// </summary>
        private const string AccessibilityFilterPublicOnly = "只看 public";

        /// <summary>
        /// 存取層級篩選器：只顯示 private 方法。
        /// </summary>
        private const string AccessibilityFilterPrivateOnly = "只看 private";

        /// <summary>
        /// 存取層級篩選器：只顯示 protected 方法。
        /// </summary>
        private const string AccessibilityFilterProtectedOnly = "只看 protected";

        // ===== 私有成員欄位 =====

        /// <summary>
        /// 目前選取的解決方案檔案路徑。
        /// </summary>
        private string solutionPath = null!;

        /// <summary>
        /// 保存最新一次檢查得到的完整方法清單，供 UI 篩選使用。
        /// </summary>
        private readonly List<MethodResult> allMethodResults = new List<MethodResult>();

        /// <summary>
        /// 存取層級篩選下拉選單。
        /// </summary>
        private ComboBox accessibilityFilterComboBox = null!;

        /// <summary>
        /// 存取層級篩選文字標籤。
        /// </summary>
        private Label accessibilityFilterLabel = null!;

        /// <summary>
        /// 構造函數。初始化 UI 組件，並設置預設的模態對話框。
        /// </summary>
        public MainForm()
        {
            InitializeComponent();
            InitializeAccessibilityFilterUi();
            // 訂閱 ListBox 的選取變更事件，控制移除按鈕的啟用狀態
            resultListBox.SelectedIndexChanged += resultListBox_SelectedIndexChanged;
        }

        /// <summary>
        /// 初始化存取層級篩選下拉選單 UI。
        /// 使用程式碼動態建立，避免直接修改 Designer 產生檔。
        /// </summary>
        private void InitializeAccessibilityFilterUi()
        {
            accessibilityFilterLabel = new Label
            {
                AutoSize = true,
                Font = new Font("Microsoft JhengHei UI", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 136),
                Location = new Point(56, 145),
                Name = "accessibilityFilterLabel",
                Text = "篩選存取層級："
            };

            accessibilityFilterComboBox = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = new Font("Microsoft JhengHei UI", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 136),
                Location = new Point(172, 141),
                Name = "accessibilityFilterComboBox",
                Size = new Size(180, 28)
            };

            accessibilityFilterComboBox.Items.Add(AccessibilityFilterAll);
            accessibilityFilterComboBox.Items.Add(AccessibilityFilterPublicOnly);
            accessibilityFilterComboBox.Items.Add(AccessibilityFilterPrivateOnly);
            accessibilityFilterComboBox.Items.Add(AccessibilityFilterProtectedOnly);
            accessibilityFilterComboBox.SelectedIndex = 0;
            accessibilityFilterComboBox.SelectedIndexChanged += accessibilityFilterComboBox_SelectedIndexChanged;

            Controls.Add(accessibilityFilterLabel);
            Controls.Add(accessibilityFilterComboBox);
        }

        /// <summary>
        /// 處理篩選下拉選單切換事件，重新套用目前的結果篩選。
        /// </summary>
        private void accessibilityFilterComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            ApplyAccessibilityFilter();
        }

        /// <summary>
        /// 根據下拉選單選項，將完整結果清單過濾後顯示到 ListBox。
        /// </summary>
        private void ApplyAccessibilityFilter()
        {
            resultListBox.Items.Clear();

            string selectedFilter = accessibilityFilterComboBox.SelectedItem?.ToString() ?? AccessibilityFilterAll;

            foreach (var methodResult in allMethodResults)
            {
                if (selectedFilter == AccessibilityFilterPublicOnly)
                {
                    if (!methodResult.Signature.StartsWith("public ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (selectedFilter == AccessibilityFilterPrivateOnly)
                {
                    if (!methodResult.Signature.StartsWith("private ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (selectedFilter == AccessibilityFilterProtectedOnly)
                {
                    if (!methodResult.Signature.StartsWith("protected ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                resultListBox.Items.Add(methodResult);
            }

            removeMethodButton.Enabled = resultListBox.SelectedItems.Count > 0;
        }

        // ===== 事件處理常式 =====

        /// <summary>
        /// 處理「檢查專案」按鈕的點擊事件。
        /// 啟動非同步檢查流程，並在完成後將結果顯示在列表框中。
        /// </summary>
        /// <param name="sender">事件來源物件（按鈕）。</param>
        /// <param name="e">事件參數。</param>
        private async void checkProjectButton_Click(object sender, EventArgs e)
        {
            resultListBox.Items.Clear();
            allMethodResults.Clear();
            // 防止重複點擊並顯示等待游標
            checkProjectButton.Enabled = false;
            UseWaitCursor = true;

            try
            {
                var warnings = new List<string>();
                var result = await ReferenceChecker.Check(solutionPath, warnings);

                if (result != null)
                {
                    MessageBox.Show($"檢查完成，計有 {result.Count} 個未參照方法。" +
                        (warnings.Count == 0 ? "" : $"\n\n載入警告：\n{string.Join("\n", warnings.Distinct())}"));

                    allMethodResults.AddRange(result);
                    ApplyAccessibilityFilter();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"檢查過程發生錯誤：{ex.Message}", "錯誤", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                checkProjectButton.Enabled = true;
                UseWaitCursor = false;
            }
        }

        /// <summary>
        /// 處理「選擇 Solution」按鈕的點擊事件。
        /// 彈出檔案選擇對話框，讓使用者選擇 .sln / .slnx 檔案。
        /// </summary>
        /// <param name="sender">事件來源物件（按鈕）。</param>
        /// <param name="e">事件參數。</param>
        private void selectSolutionButton_Click(object sender, EventArgs e)
        {
            // 清空之前的結果
            resultListBox.Items.Clear();
            allMethodResults.Clear();

            // 建立並顯示開啟檔案對話框
            using (OpenFileDialog openFileDialog = new OpenFileDialog())
            {
                // 設定檔案類型篩選器：只顯示 .sln /.slnx檔案
                openFileDialog.Filter = "Solution/Project Files (*.sln;*.slnx;*.csproj)|*.sln;*.slnx;*.csproj";
                openFileDialog.Title = "Select a Solution or Project File";

                // 顯示對話框並取得使用者選擇的結果
                var result = openFileDialog.ShowDialog();

                // ===== 驗證使用者的選擇 =====
                if (result == DialogResult.OK)
                {
                    string ext = Path.GetExtension(openFileDialog.FileName).ToLower();
                    // 確認副檔名為 .sln / .slnx （不區分大小寫）
                    if (ext == ".sln" || ext == ".slnx" || ext == ".csproj")
                    {
                        // 儲存選取的檔案路徑
                        solutionPath = openFileDialog.FileName;
                        // 啟用「檢查專案」按鈕
                        checkProjectButton.Enabled = true;
                        // 在標籤上顯示選取的路徑
                        labelSolution.Text = solutionPath;
                    }
                }
                else
                {
                    // 若選擇無效，顯示警告訊息
                    MessageBox.Show("請選擇有效的 .sln/.slnx/.csproj 檔案。", "無效的檔案", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    // 停用「檢查專案」按鈕
                    checkProjectButton.Enabled = false;
                }
            }
        }

        /// <summary>
        /// 處理 ListBox 選取項目變更的事件。
        /// 當有選取項目時啟用「移除方法」按鈕，無選取時停用。
        /// </summary>
        /// <param name="sender">事件來源物件。</param>
        /// <param name="e">事件參數。</param>
        private void resultListBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            // 只有在有選取項目時才啟用移除按鈕
            removeMethodButton.Enabled = resultListBox.SelectedItems.Count > 0;
        }

        /// <summary>
        /// 處理「移除方法」按鈕的點擊事件。
        /// 支援多選刪除，批次刪除所有選取的未參照方法。
        /// 若方法有實作介面也會一併刪除介面中的方法宣告。
        /// </summary>
        /// <param name="sender">事件來源物件（按鈕）。</param>
        /// <param name="e">事件參數。</param>
        private async void removeMethodButton_Click(object sender, EventArgs e)
        {
            // 取得所有選取的方法結果
            var methods = resultListBox.SelectedItems.Cast<MethodResult>().ToList();
            if (methods.Count == 0) return;

            // 先計算連帶刪除的方法，讓使用者確認完整範圍
            List<MethodResult> cascaded;
            removeMethodButton.Enabled = false;
            checkProjectButton.Enabled = false;
            UseWaitCursor = true;
            try
            {
                cascaded = await ReferenceChecker.GetCascadedMethodsAsync(solutionPath, methods);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"計算刪除範圍時發生錯誤：{ex.Message}", "錯誤", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            finally
            {
                removeMethodButton.Enabled = true;
                checkProjectButton.Enabled = true;
                UseWaitCursor = false;
            }

            // 彈出確認對話框，顯示即將刪除的方法數量及清單
            string methodList = string.Join("\n", methods.Select(method => method.DisplayName));
            var confirmResult = MessageBox.Show(
                $"即將刪除 {methods.Count} 個方法：\n{methodList}\n\n" +
                (cascaded.Count == 0 ? "" :
                    $"另會連帶刪除 {cascaded.Count} 個方法：\n{string.Join("\n", cascaded)}\n\n") +
                "確定要繼續嗎？",
                "確認刪除",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            // 使用者取消
            if (confirmResult != DialogResult.Yes) return;

            // 停用按鈕防止重複點擊並顯示等待游標
            removeMethodButton.Enabled = false;
            checkProjectButton.Enabled = false;
            UseWaitCursor = true;

            try
            {
                // 執行批次刪除
                var (result, message) = await ReferenceChecker.RemoveMethodsAsync(solutionPath, methods);

                // 顯示結果
                if (result == RemoveResult.Success)
                {
                    MessageBox.Show(message, "刪除成功", MessageBoxButtons.OK, MessageBoxIcon.Information);

                    // 重新執行檢查以更新清單
                    resultListBox.Items.Clear();
                    allMethodResults.Clear();
                    var checkResult = await ReferenceChecker.Check(solutionPath);
                    if (checkResult != null)
                    {
                        allMethodResults.AddRange(checkResult);
                        ApplyAccessibilityFilter();
                        MessageBox.Show($"重新檢查完成，計有 {checkResult.Count} 個未參照方法。");
                    }
                }
                else if (result == RemoveResult.Partial)
                {
                    MessageBox.Show(message, "部分刪除成功", MessageBoxButtons.OK, MessageBoxIcon.Warning);

                    // 部分成功仍需重新檢查以更新清單
                    resultListBox.Items.Clear();
                    allMethodResults.Clear();
                    var checkResult = await ReferenceChecker.Check(solutionPath);
                    if (checkResult != null)
                    {
                        allMethodResults.AddRange(checkResult);
                        ApplyAccessibilityFilter();
                        MessageBox.Show($"重新檢查完成，計有 {checkResult.Count} 個未參照方法。");
                    }
                }
                else
                {
                    MessageBox.Show(message, "刪除失敗", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"刪除過程發生錯誤：{ex.Message}", "錯誤", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                checkProjectButton.Enabled = true;
                UseWaitCursor = false;
                removeMethodButton.Enabled = resultListBox.SelectedItems.Count > 0;
            }
        }
    }
}
