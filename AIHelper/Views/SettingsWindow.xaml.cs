// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIHelper.Models;
using AIHelper.Services;

namespace AIHelper.Views
{
    public partial class SettingsWindow : Window
    {
        /// <summary>
        /// 「批量生图」页的序号（批量生图窗口的"参数设置"按钮直接打开这一页）
        /// </summary>
        public const int BatchImageTabIndex = 6;

        private AppSettings _settings;
        private ActionItem _selectedAction;
        private readonly HotkeyCaptureHelper _panelHotkeyCapture;
        private readonly HotkeyCaptureHelper _mainWindowHotkeyCapture;
        private readonly HotkeyCaptureHelper _screenshotHotkeyCapture;

        public SettingsWindow(int initialTabIndex = 0)
        {
            InitializeComponent();
            LanguageManager.Instance.LanguageChanged += LanguageManager_LanguageChanged;
            this.Unloaded += (s, e) => LanguageManager.Instance.LanguageChanged -= LanguageManager_LanguageChanged;
            _panelHotkeyCapture = HotkeyCaptureHelper.Attach(
                txtPanelHotkey,
                () => HotkeyService.FormatHotkey(_settings?.PanelHotkeyModifiers, _settings?.PanelHotkeyKey),
                OnPanelHotkeyCommitted);
            _mainWindowHotkeyCapture = HotkeyCaptureHelper.Attach(
                txtMainWindowHotkey,
                () => HotkeyService.FormatHotkey(_settings?.MainWindowHotkeyModifiers, _settings?.MainWindowHotkeyKey),
                OnMainWindowHotkeyCommitted);
            _screenshotHotkeyCapture = HotkeyCaptureHelper.Attach(
                txtScreenshotHotkey,
                () => HotkeyService.FormatHotkey(_settings?.ScreenshotHotkeyModifiers, _settings?.ScreenshotHotkeyKey),
                OnScreenshotHotkeyCommitted);
            this.Closed += (s, e) =>
            {
                _panelHotkeyCapture?.Dispose();
                _mainWindowHotkeyCapture?.Dispose();
                _screenshotHotkeyCapture?.Dispose();
            };
            LoadSettings();
            SelectTab(initialTabIndex);
        }

        public void SelectTab(int index)
        {
            if (tabControl != null && index >= 0 && index < tabControl.Items.Count)
            {
                tabControl.SelectedIndex = index;
            }
        }

        private void LanguageManager_LanguageChanged(object sender, EventArgs e)
        {
            UpdateAutoHideTip();
            UpdateBatchSavePathTip();
        }

        private void LoadSettings()
        {
            _settings = SettingsService.Instance.Load();
            chkShowMainWindow.IsChecked = _settings.ShowMainWindowOnStartup;
            chkAutoStart.IsChecked = _settings.AutoStart;
            chkAutoSubmit.IsChecked = _settings.AutoSubmit;
            chkEnableContextMenu.IsChecked = _settings.EnableContextMenu;
            chkEnableSelectionToolbar.IsChecked = _settings.EnableSelectionToolbar;
            int copyMode = _settings.SelectionToolbarCopyMode;
            if (copyMode == 1) cbiCopyFirst.IsSelected = true;
            else if (copyMode == 2) cbiCopyLast.IsSelected = true;
            else cbiCopyDisabled.IsSelected = true;
            chkAutoCheckUpdate.IsChecked = _settings.AutoCheckUpdate;

            int mode = _settings.SelectionAppScopeMode;
            if (mode == 1) rbScopeInclude.IsChecked = true;
            else if (mode == 2) rbScopeExclude.IsChecked = true;
            else rbScopeAll.IsChecked = true;

            txtSelectionAppScopeApps.Text = _settings.SelectionAppScopeApps ?? "";
            txtSelectionToolbarAutoHideSeconds.Text = (_settings.SelectionToolbarAutoHideSeconds > 0 ? _settings.SelectionToolbarAutoHideSeconds : 3).ToString();

            txtSimulateMinInterval.Text = (_settings.SimulateVisitMinIntervalSeconds > 0 ? _settings.SimulateVisitMinIntervalSeconds : 0.5).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            txtSimulateMaxInterval.Text = (_settings.SimulateVisitMaxIntervalSeconds > 0 ? _settings.SimulateVisitMaxIntervalSeconds : 3.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            txtSimulateMinDistance.Text = (_settings.SimulateVisitMinScrollDistance > 0 ? _settings.SimulateVisitMinScrollDistance : 100).ToString();
            txtSimulateMaxDistance.Text = (_settings.SimulateVisitMaxScrollDistance > 0 ? _settings.SimulateVisitMaxScrollDistance : 300).ToString();
            chkSimulateUseProxy.IsChecked = _settings.SimulateVisitUseProxy;

            txtBatchSavePath.Text = _settings.BatchImageSavePath ?? "";
            txtBatchTimeout.Text = _settings.BatchImageTimeoutSeconds.ToString();
            txtBatchRetry.Text = _settings.BatchImageRetryCount.ToString();
            txtBatchMinInterval.Text = _settings.BatchImageMinIntervalSeconds.ToString();
            txtBatchMaxInterval.Text = _settings.BatchImageMaxIntervalSeconds.ToString();
            UpdateBatchSavePathTip();

            LoadTabCloseSetting(
                _settings.InactiveTabCloseMinutes,
                AppSettings.DefaultInactiveTabCloseMinutes,
                cbiInactiveCloseMinutes, cbiInactiveCloseImmediate, cbiInactiveCloseNever,
                txtInactiveTabCloseMinutes);
            LoadTabCloseSetting(
                _settings.AllTabsCloseMinutes,
                AppSettings.DefaultAllTabsCloseMinutes,
                cbiAllCloseMinutes, cbiAllCloseImmediate, cbiAllCloseNever,
                txtAllTabsCloseMinutes);
            UpdateTabCloseControlStates();

            UpdateSelectionToolbarControlStates();
            UpdateAutoHideTip();
            txtProxyServer.Text = _settings.ProxyServer ?? "";
            tbProjectUrl.Text = _settings.ProjectUrl;
            tbUpdateUrl.Text = _settings.UpdateUrl;
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            if (ver != null)
            {
                tbVersion.Text = ver.Revision > 0 
                    ? $"v{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}" 
                    : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
            }

            if (string.Equals(_settings.Language, "en", StringComparison.OrdinalIgnoreCase))
            {
                cbiLangEn.IsSelected = true;
            }
            else
            {
                cbiLangZh.IsSelected = true;
            }

            if (_settings.Platforms != null && _settings.Platforms.Count > 0)
            {
                var activePlatform = _settings.Platforms.FirstOrDefault(p => p.Id == _settings.ActivePlatformId)
                                  ?? _settings.Platforms.FirstOrDefault(p => p.IsActive)
                                  ?? _settings.Platforms[0];

                foreach (var p in _settings.Platforms)
                {
                    p.IsActive = (p == activePlatform);
                }
                _settings.ActivePlatformId = activePlatform.Id;
            }

            if (_settings.Actions != null)
            {
                _settings.Actions = _settings.Actions.OrderBy(a => a.SortOrder).ToList();
                for (int i = 0; i < _settings.Actions.Count; i++)
                {
                    _settings.Actions[i].SortOrder = i + 1;
                }
            }

            dgPlatforms.ItemsSource = _settings.Platforms;
            dgActions.ItemsSource = _settings.Actions;
            txtPanelHotkey.Text = HotkeyService.FormatHotkey(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey);
            txtMainWindowHotkey.Text = HotkeyService.FormatHotkey(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey);
            txtScreenshotHotkey.Text = HotkeyService.FormatHotkey(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey);

            ValidatePanelHotkeyConflict();
            ValidateMainWindowHotkeyConflict();
            ValidateScreenshotHotkeyConflict();

            // Set up platform name converter for actions DataGrid
            UpdateActionPlatformColumnBinding();
        }

        private void UpdateActionPlatformColumnBinding()
        {
            if (colActionPlatform != null && _settings?.Platforms != null)
            {
                var converter = new Converters.PlatformIdToNameConverter { Platforms = _settings.Platforms };
                var binding = new System.Windows.Data.Binding("PlatformId") { Converter = converter };
                colActionPlatform.Binding = binding;
            }
        }

        private void RbPlatformActive_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.DataContext is AiPlatform selectedPlatform)
            {
                foreach (var p in _settings.Platforms)
                {
                    p.IsActive = (p == selectedPlatform);
                }
                _settings.ActivePlatformId = selectedPlatform.Id;
            }
        }

        private bool SaveSettings()
        {
            // Validate all hotkey conflicts before saving
            var conflicts = CheckAllHotkeyConflicts();
            if (conflicts.Count > 0)
            {
                MessageBox.Show(
                    LanguageManager.Instance.GetString("Hotkey_Conflict_SaveError", string.Join("\n", conflicts)),
                    LanguageManager.Instance["Notice"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            if (_settings.Actions != null)
            {
                _settings.Actions = _settings.Actions.OrderBy(a => a.SortOrder).ToList();
            }

            if (_settings.Platforms.Count == 0)
            {
                MessageBox.Show(LanguageManager.Instance["Settings_Platform_EmptyWarn"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            string selectedLang = cbiLangEn.IsSelected ? "en" : "zh";
            _settings.Language = selectedLang;
            LanguageManager.Instance.CurrentLanguage = selectedLang;

            _settings.ShowMainWindowOnStartup = chkShowMainWindow.IsChecked == true;
            _settings.AutoStart = chkAutoStart.IsChecked == true;
            _settings.AutoSubmit = chkAutoSubmit.IsChecked == true;
            _settings.EnableContextMenu = chkEnableContextMenu.IsChecked == true;
            _settings.EnableSelectionToolbar = chkEnableSelectionToolbar.IsChecked == true;
            int copyMode = 0;
            if (cbiCopyFirst.IsSelected) copyMode = 1;
            else if (cbiCopyLast.IsSelected) copyMode = 2;
            _settings.SelectionToolbarCopyMode = copyMode;
            _settings.AutoCheckUpdate = chkAutoCheckUpdate.IsChecked == true;
            _settings.ConfigVersion = AppSettings.CurrentConfigVersion;

            if (int.TryParse(txtSelectionToolbarAutoHideSeconds.Text?.Trim(), out int autoHideSec) && autoHideSec > 0)
            {
                _settings.SelectionToolbarAutoHideSeconds = autoHideSec;
            }
            else
            {
                _settings.SelectionToolbarAutoHideSeconds = 3;
            }

            int appScopeMode = 0;
            if (rbScopeInclude.IsChecked == true) appScopeMode = 1;
            else if (rbScopeExclude.IsChecked == true) appScopeMode = 2;
            _settings.SelectionAppScopeMode = appScopeMode;
            _settings.SelectionAppScopeApps = txtSelectionAppScopeApps.Text?.Trim() ?? "";

            // Validate and save simulation settings
            string rawMinInt = txtSimulateMinInterval.Text?.Trim();
            string rawMaxInt = txtSimulateMaxInterval.Text?.Trim();
            string rawMinDist = txtSimulateMinDistance.Text?.Trim();
            string rawMaxDist = txtSimulateMaxDistance.Text?.Trim();

            if (!double.TryParse(rawMinInt, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minInterval) &&
                !double.TryParse(rawMinInt, out minInterval))
            {
                minInterval = -1;
            }

            if (!double.TryParse(rawMaxInt, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double maxInterval) &&
                !double.TryParse(rawMaxInt, out maxInterval))
            {
                maxInterval = -1;
            }

            if (!int.TryParse(rawMinDist, out int minDistance))
            {
                minDistance = -1;
            }

            if (!int.TryParse(rawMaxDist, out int maxDistance))
            {
                maxDistance = -1;
            }

            if (minInterval <= 0 || maxInterval < minInterval || minDistance <= 0 || maxDistance < minDistance)
            {
                MessageBox.Show(
                    LanguageManager.Instance["Settings_Simulate_ValidateError"],
                    LanguageManager.Instance["Notice"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            _settings.SimulateVisitMinIntervalSeconds = minInterval;
            _settings.SimulateVisitMaxIntervalSeconds = maxInterval;
            _settings.SimulateVisitMinScrollDistance = minDistance;
            _settings.SimulateVisitMaxScrollDistance = maxDistance;
            _settings.SimulateVisitUseProxy = chkSimulateUseProxy.IsChecked == true;

            // Validate and save batch image settings
            string batchSavePath = txtBatchSavePath.Text?.Trim() ?? "";
            bool batchValid = int.TryParse(txtBatchTimeout.Text?.Trim(), out int batchTimeout) &
                              int.TryParse(txtBatchRetry.Text?.Trim(), out int batchRetry) &
                              int.TryParse(txtBatchMinInterval.Text?.Trim(), out int batchMinInterval) &
                              int.TryParse(txtBatchMaxInterval.Text?.Trim(), out int batchMaxInterval);
            if (!batchValid ||
                !BatchImageOptions.IsValid(batchTimeout, batchRetry, batchMinInterval, batchMaxInterval) ||
                !IsValidBatchSavePath(batchSavePath))
            {
                tabControl.SelectedIndex = BatchImageTabIndex;
                MessageBox.Show(
                    LanguageManager.Instance["Settings_Batch_ValidateError"],
                    LanguageManager.Instance["Notice"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            _settings.BatchImageSavePath = batchSavePath;
            _settings.BatchImageTimeoutSeconds = batchTimeout;
            _settings.BatchImageRetryCount = batchRetry;
            _settings.BatchImageMinIntervalSeconds = batchMinInterval;
            _settings.BatchImageMaxIntervalSeconds = batchMaxInterval;
            
            if (!TryReadTabCloseSetting(cmbInactiveTabCloseMode, txtInactiveTabCloseMinutes, out int inactiveTabCloseMinutes) ||
                !TryReadTabCloseSetting(cmbAllTabsCloseMode, txtAllTabsCloseMinutes, out int allTabsCloseMinutes))
            {
                tabControl.SelectedIndex = 0;
                MessageBox.Show(
                    LanguageManager.Instance["Settings_General_TabCloseValidateError"],
                    LanguageManager.Instance["Notice"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }
            _settings.InactiveTabCloseMinutes = inactiveTabCloseMinutes;
            _settings.AllTabsCloseMinutes = allTabsCloseMinutes;

            string newProxy = txtProxyServer.Text?.Trim() ?? "";
            bool proxyChanged = (_settings.ProxyServer ?? "") != newProxy;
            _settings.ProxyServer = newProxy;

            AutoStartService.SetAutoStart(_settings.AutoStart);
            FileContextMenuService.SetContextMenuEnabled(_settings.EnableContextMenu, _settings.Actions);

            var activePlatform = _settings.Platforms.FirstOrDefault(p => p.IsActive);
            if (activePlatform != null)
            {
                _settings.ActivePlatformId = activePlatform.Id;
            }
            else if (_settings.Platforms.Count > 0)
            {
                _settings.Platforms[0].IsActive = true;
                _settings.ActivePlatformId = _settings.Platforms[0].Id;
            }

            SettingsService.Instance.Save(_settings);

            if (proxyChanged)
            {
                MessageBox.Show(LanguageManager.Instance["Settings_ProxyChangedNotice"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return true;
        }

        private void ChkEnableContextMenu_Click(object sender, RoutedEventArgs e)
        {
            bool enable = chkEnableContextMenu.IsChecked == true;
            bool success = FileContextMenuService.SetContextMenuEnabled(enable, _settings.Actions);
            if (!success)
            {
                chkEnableContextMenu.IsChecked = !enable;
                MessageBox.Show(
                    LanguageManager.Instance["ContextMenu_AuthFailed"],
                    LanguageManager.Instance["Notice"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                _settings.EnableContextMenu = enable;
            }
        }

        private static void LoadTabCloseSetting(
            int configuredMinutes,
            int defaultMinutes,
            ComboBoxItem cbiMinutes,
            ComboBoxItem cbiImmediate,
            ComboBoxItem cbiNever,
            TextBox txtMinutes)
        {
            int normalized = AiTabLifecyclePolicy.NormalizeCloseMinutes(configuredMinutes);
            if (normalized == AppSettings.TabCloseNever)
            {
                cbiNever.IsSelected = true;
                txtMinutes.Text = defaultMinutes.ToString();
            }
            else if (normalized == AppSettings.TabCloseImmediately)
            {
                cbiImmediate.IsSelected = true;
                txtMinutes.Text = defaultMinutes.ToString();
            }
            else
            {
                cbiMinutes.IsSelected = true;
                txtMinutes.Text = normalized.ToString();
            }
        }

        private static bool TryReadTabCloseSetting(ComboBox cmbMode, TextBox txtMinutes, out int resultMinutes)
        {
            resultMinutes = AppSettings.TabCloseNever;
            string tag = (cmbMode?.SelectedItem as ComboBoxItem)?.Tag as string ?? "minutes";
            if (tag == "never")
            {
                resultMinutes = AppSettings.TabCloseNever;
                return true;
            }
            if (tag == "immediate")
            {
                resultMinutes = AppSettings.TabCloseImmediately;
                return true;
            }
            if (int.TryParse(txtMinutes?.Text?.Trim(), out int minutes) && minutes > 0)
            {
                resultMinutes = minutes;
                return true;
            }
            return false;
        }

        private void CmbTabCloseMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateTabCloseControlStates();
        }

        private void UpdateTabCloseControlStates()
        {
            bool inactiveUseMinutes = ((cmbInactiveTabCloseMode?.SelectedItem as ComboBoxItem)?.Tag as string) == "minutes";
            if (txtInactiveTabCloseMinutes != null)
            {
                txtInactiveTabCloseMinutes.IsEnabled = inactiveUseMinutes;
                txtInactiveTabCloseMinutes.Visibility = inactiveUseMinutes ? Visibility.Visible : Visibility.Collapsed;
            }
            if (tbInactiveTabCloseMinutesUnit != null)
            {
                tbInactiveTabCloseMinutesUnit.Visibility = inactiveUseMinutes ? Visibility.Visible : Visibility.Collapsed;
            }

            bool allUseMinutes = ((cmbAllTabsCloseMode?.SelectedItem as ComboBoxItem)?.Tag as string) == "minutes";
            if (txtAllTabsCloseMinutes != null)
            {
                txtAllTabsCloseMinutes.IsEnabled = allUseMinutes;
                txtAllTabsCloseMinutes.Visibility = allUseMinutes ? Visibility.Visible : Visibility.Collapsed;
            }
            if (tbAllTabsCloseMinutesUnit != null)
            {
                tbAllTabsCloseMinutesUnit.Visibility = allUseMinutes ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void ChkEnableSelectionToolbar_Click(object sender, RoutedEventArgs e)
        {
            UpdateSelectionToolbarControlStates();
        }

        private void RbScope_CheckedChanged(object sender, RoutedEventArgs e)
        {
            UpdateSelectionToolbarControlStates();
        }

        private void UpdateSelectionToolbarControlStates()
        {
            bool isSelectionEnabled = chkEnableSelectionToolbar.IsChecked == true;
            if (tbSelectionToolbarCopy != null)
                tbSelectionToolbarCopy.IsEnabled = isSelectionEnabled;
            if (cmbSelectionToolbarCopy != null)
                cmbSelectionToolbarCopy.IsEnabled = isSelectionEnabled;

            if (rbScopeAll != null) rbScopeAll.IsEnabled = isSelectionEnabled;
            if (rbScopeInclude != null) rbScopeInclude.IsEnabled = isSelectionEnabled;
            if (rbScopeExclude != null) rbScopeExclude.IsEnabled = isSelectionEnabled;

            bool isCustomScope = isSelectionEnabled && (rbScopeInclude?.IsChecked == true || rbScopeExclude?.IsChecked == true);
            if (txtSelectionAppScopeApps != null)
                txtSelectionAppScopeApps.IsEnabled = isCustomScope;
            if (btnSelectApps != null)
                btnSelectApps.IsEnabled = isCustomScope;

            if (txtSelectionToolbarAutoHideSeconds != null)
                txtSelectionToolbarAutoHideSeconds.IsEnabled = isSelectionEnabled;
            if (tbSelectionToolbarAutoHideTip != null)
                tbSelectionToolbarAutoHideTip.IsEnabled = isSelectionEnabled;
        }

        private void TxtSelectionToolbarAutoHideSeconds_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateAutoHideTip();
        }

        private void UpdateAutoHideTip()
        {
            if (tbSelectionToolbarAutoHideTip == null) return;

            int sec = 3;
            if (txtSelectionToolbarAutoHideSeconds != null && int.TryParse(txtSelectionToolbarAutoHideSeconds.Text?.Trim(), out int parsed) && parsed > 0)
            {
                sec = parsed;
            }
            tbSelectionToolbarAutoHideTip.Text = LanguageManager.Instance.GetString("Settings_General_SelectionToolbarAutoHideTip", sec);
        }

        private void BtnSelectApps_Click(object sender, RoutedEventArgs e)
        {
            string currentText = txtSelectionAppScopeApps.Text ?? "";
            var dialog = new AppSelectionWindow(currentText)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true && dialog.SelectedProcessNames != null)
            {
                if (dialog.ResultMode == AppSelectionResultMode.Replace)
                {
                    txtSelectionAppScopeApps.Text = string.Join("\n", dialog.SelectedProcessNames);
                }
                else
                {
                    var existingItems = (txtSelectionAppScopeApps.Text ?? "")
                        .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToList();

                    var newSet = new HashSet<string>(existingItems, StringComparer.OrdinalIgnoreCase);
                    foreach (var app in dialog.SelectedProcessNames)
                    {
                        newSet.Add(app);
                    }

                    txtSelectionAppScopeApps.Text = string.Join("\n", newSet);
                }
            }
        }

        private void BtnOpenProject_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl(tbProjectUrl.Text?.Trim());
        }

        private void BtnOpenUpdate_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl(tbUpdateUrl.Text?.Trim());
        }

        private void TbProjectUrl_MouseDown(object sender, MouseButtonEventArgs e)
        {
            OpenUrl(tbProjectUrl.Text?.Trim());
        }

        private void TbUpdateUrl_MouseDown(object sender, MouseButtonEventArgs e)
        {
            OpenUrl(tbUpdateUrl.Text?.Trim());
        }

        private void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    url = "https://" + url;
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(LanguageManager.Instance.GetString("Settings_About_OpenUrlError", ex.Message), LanguageManager.Instance["Error"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (SaveSettings())
            {
                this.DialogResult = true;
                this.Close();
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            this.DialogResult = false;
            this.Close();
        }

        /// <summary>
        /// 保存后打开批量生图窗口（页面预设的录制在那里）。设置窗口是模态的，由 MainWindow 在它关闭后再打开。
        /// </summary>
        public bool OpenBatchImageRequested { get; private set; }

        private void BtnOpenBatchPreset_Click(object sender, RoutedEventArgs e)
        {
            if (SaveSettings())
            {
                OpenBatchImageRequested = true;
                this.DialogResult = true;
                this.Close();
            }
        }

        private void BtnAddPlatform_Click(object sender, RoutedEventArgs e)
        {
            AddPlatform(LanguageManager.Instance["Settings_Platform_NewPlatform"], "https://");
        }

        private void BtnDeletePlatform_Click(object sender, RoutedEventArgs e)
        {
            if (dgPlatforms.SelectedItem is AiPlatform p)
            {
                bool wasActive = p.IsActive;
                _settings.Platforms.Remove(p);
                if (wasActive && _settings.Platforms.Count > 0)
                {
                    _settings.Platforms[0].IsActive = true;
                    _settings.ActivePlatformId = _settings.Platforms[0].Id;
                }
                dgPlatforms.Items.Refresh();
            }
        }

        private void BtnEditPlatform_Click(object sender, RoutedEventArgs e)
        {
            if (dgPlatforms.SelectedItem is AiPlatform platform)
            {
                var editWindow = new PlatformEditWindow(platform, LanguageManager.Instance["PlatformEdit_Title_Edit"]);
                editWindow.Owner = this;
                if (editWindow.ShowDialog() == true)
                {
                    dgPlatforms.Items.Refresh();
                }
            }
            else
            {
                MessageBox.Show(LanguageManager.Instance["Settings_Platform_SelectEditWarn"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnAddClaude_Click(object sender, RoutedEventArgs e) => AddPlatform("Claude", "https://claude.ai/new");
        private void BtnAddGemini_Click(object sender, RoutedEventArgs e) => AddPlatform("Gemini", "https://gemini.google.com/app");
        private void BtnAddDeepSeek_Click(object sender, RoutedEventArgs e) => AddPlatform("DeepSeek", "https://chat.deepseek.com/");

        private void AddPlatform(string name, string url)
        {
            var newPlatform = new AiPlatform
            {
                Id = Guid.NewGuid().ToString(),
                Name = name,
                Url = url,
                IsActive = _settings.Platforms.Count == 0
            };

            var editWindow = new PlatformEditWindow(newPlatform, LanguageManager.Instance["PlatformEdit_Title_Add"]);
            editWindow.Owner = this;
            if (editWindow.ShowDialog() == true)
            {
                if (newPlatform.IsActive)
                {
                    foreach (var p in _settings.Platforms)
                    {
                        p.IsActive = (p == newPlatform);
                    }
                    _settings.ActivePlatformId = newPlatform.Id;
                }
                _settings.Platforms.Add(newPlatform);
                dgPlatforms.Items.Refresh();
                dgPlatforms.SelectedItem = newPlatform;
            }
        }

        private void BtnAddAction_Click(object sender, RoutedEventArgs e)
        {
            int nextSort = (_settings.Actions != null && _settings.Actions.Count > 0)
                ? _settings.Actions.Max(a => a.SortOrder) + 1
                : 1;

            var newAction = new ActionItem
            {
                Id = Guid.NewGuid().ToString(),
                Name = LanguageManager.Instance["Settings_Action_NewAction"],
                Prompt = "{content}",
                HotkeyModifiers = "",
                HotkeyKey = "",
                SortOrder = nextSort,
                Icon = ""
            };

            var editWindow = new ActionEditWindow(newAction, LanguageManager.Instance["ActionEdit_Title_Add"], _settings.Platforms, _settings);
            editWindow.Owner = this;
            if (editWindow.ShowDialog() == true)
            {
                _settings.Actions.Add(newAction);
                _settings.Actions = _settings.Actions.OrderBy(a => a.SortOrder).ToList();
                dgActions.ItemsSource = null;
                dgActions.ItemsSource = _settings.Actions;
                dgActions.SelectedItem = newAction;
                ValidatePanelHotkeyConflict();
                ValidateMainWindowHotkeyConflict();
                ValidateScreenshotHotkeyConflict();
            }
        }

        private void BtnEditAction_Click(object sender, RoutedEventArgs e)
        {
            if (dgActions.SelectedItem is ActionItem selectedAction)
            {
                var clone = new ActionItem
                {
                    Id = selectedAction.Id,
                    Name = selectedAction.Name,
                    Prompt = selectedAction.Prompt,
                    HotkeyModifiers = selectedAction.HotkeyModifiers,
                    HotkeyKey = selectedAction.HotkeyKey,
                    IsBuiltIn = selectedAction.IsBuiltIn,
                    SortOrder = selectedAction.SortOrder,
                    Icon = selectedAction.Icon,
                    PlatformId = selectedAction.PlatformId,
                    ActionType = selectedAction.ActionType
                };

                var editWindow = new ActionEditWindow(clone, LanguageManager.Instance["ActionEdit_Title_Edit"], _settings.Platforms, _settings);
                editWindow.Owner = this;
                if (editWindow.ShowDialog() == true)
                {
                    selectedAction.Name = clone.Name;
                    selectedAction.Prompt = clone.Prompt;
                    selectedAction.HotkeyModifiers = clone.HotkeyModifiers;
                    selectedAction.HotkeyKey = clone.HotkeyKey;
                    selectedAction.SortOrder = clone.SortOrder;
                    selectedAction.Icon = clone.Icon;
                    selectedAction.PlatformId = clone.PlatformId;

                    _settings.Actions = _settings.Actions.OrderBy(a => a.SortOrder).ToList();
                    dgActions.ItemsSource = null;
                    dgActions.ItemsSource = _settings.Actions;
                    dgActions.SelectedItem = selectedAction;
                    ValidatePanelHotkeyConflict();
                    ValidateMainWindowHotkeyConflict();
                    ValidateScreenshotHotkeyConflict();
                }
            }
            else
            {
                MessageBox.Show(LanguageManager.Instance["Settings_Action_SelectEditWarn"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnDeleteAction_Click(object sender, RoutedEventArgs e)
        {
            if (dgActions.SelectedItem is ActionItem a)
            {
                if (a.IsBatchImage)
                {
                    MessageBox.Show(LanguageManager.Instance["Settings_Action_CannotDeleteBatch"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                _settings.Actions.Remove(a);
                for (int i = 0; i < _settings.Actions.Count; i++)
                {
                    _settings.Actions[i].SortOrder = i + 1;
                }
                dgActions.ItemsSource = null;
                dgActions.ItemsSource = _settings.Actions;
                ValidatePanelHotkeyConflict();
                ValidateMainWindowHotkeyConflict();
                ValidateScreenshotHotkeyConflict();
            }
        }

        private void ReorderAction(ActionItem action, int direction)
        {
            if (action == null || _settings.Actions == null) return;

            int currentIndex = _settings.Actions.IndexOf(action);
            if (currentIndex < 0) return;

            int newIndex = currentIndex + direction;
            if (newIndex < 0 || newIndex >= _settings.Actions.Count) return;

            var temp = _settings.Actions[currentIndex];
            _settings.Actions[currentIndex] = _settings.Actions[newIndex];
            _settings.Actions[newIndex] = temp;

            for (int i = 0; i < _settings.Actions.Count; i++)
            {
                _settings.Actions[i].SortOrder = i + 1;
            }

            dgActions.ItemsSource = null;
            dgActions.ItemsSource = _settings.Actions;
            dgActions.SelectedItem = action;
        }

        private void BtnMoveUpAction_Click(object sender, RoutedEventArgs e)
        {
            if (dgActions.SelectedItem is ActionItem action)
            {
                ReorderAction(action, -1);
            }
        }

        private void BtnMoveDownAction_Click(object sender, RoutedEventArgs e)
        {
            if (dgActions.SelectedItem is ActionItem action)
            {
                ReorderAction(action, 1);
            }
        }

        private void BtnRowMoveUp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is ActionItem action)
            {
                ReorderAction(action, -1);
            }
        }

        private void BtnRowMoveDown_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is ActionItem action)
            {
                ReorderAction(action, 1);
            }
        }

        private void DgActions_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedAction = dgActions.SelectedItem as ActionItem;
        }

        private void BtnBackupConfig_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var configDir = SettingsService.Instance.GetSettingsDirectory();
                var configFile = Path.Combine(configDir, "settings.json");

                if (!File.Exists(configFile))
                {
                    MessageBox.Show(LanguageManager.Instance["Settings_Other_NoConfigFile"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = LanguageManager.Instance["Settings_Other_BackupConfig"],
                    Filter = "JSON Files (*.json)|*.json",
                    FileName = $"AIHelper_settings_backup_{DateTime.Now:yyyyMMdd_HHmmss}.json",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                };

                if (saveDialog.ShowDialog() == true)
                {
                    File.Copy(configFile, saveDialog.FileName, true);
                    MessageBox.Show(LanguageManager.Instance["Settings_Other_BackupSuccess"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(LanguageManager.Instance.GetString("Settings_Other_BackupFailed", ex.Message), LanguageManager.Instance["Error"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnRestoreConfig_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var openDialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = LanguageManager.Instance["Settings_Other_RestoreConfig"],
                    Filter = "JSON Files (*.json)|*.json",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                };

                if (openDialog.ShowDialog() == true)
                {
                    var result = MessageBox.Show(
                        LanguageManager.Instance["Settings_Other_RestoreConfirm"],
                        LanguageManager.Instance["Notice"],
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.Yes)
                    {
                        var configDir = SettingsService.Instance.GetSettingsDirectory();
                        var configFile = Path.Combine(configDir, "settings.json");

                        File.Copy(openDialog.FileName, configFile, true);
                        LoadSettings();
                        MessageBox.Show(LanguageManager.Instance["Settings_Other_RestoreSuccess"], LanguageManager.Instance["Notice"], MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(LanguageManager.Instance.GetString("Settings_Other_RestoreFailed", ex.Message), LanguageManager.Instance["Error"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var configDir = SettingsService.Instance.GetSettingsDirectory();
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = configDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(LanguageManager.Instance.GetString("Settings_Other_OpenDirFailed", ex.Message), LanguageManager.Instance["Error"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void UpdateBatchSavePathTip()
        {
            if (tbBatchSavePathTip == null) return;
            tbBatchSavePathTip.Text = LanguageManager.Instance.GetString("Settings_Batch_SavePathTip", AppSettings.GetDefaultBatchImageSaveRoot());
        }

        /// <summary>
        /// 保存路径可以为空（使用默认路径），否则必须是合法的完整路径
        /// </summary>
        private static bool IsValidBatchSavePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            try
            {
                return Path.IsPathRooted(path) && !string.IsNullOrEmpty(Path.GetFullPath(path));
            }
            catch
            {
                return false;
            }
        }

        private string GetEffectiveBatchSavePath()
        {
            string path = txtBatchSavePath.Text?.Trim();
            return IsValidBatchSavePath(path) && !string.IsNullOrEmpty(path) ? path : AppSettings.GetDefaultBatchImageSaveRoot();
        }

        private void BtnBrowseBatchSavePath_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = LanguageManager.Instance["Settings_Batch_BrowseTitle"],
                ShowNewFolderButton = true
            })
            {
                string current = GetEffectiveBatchSavePath();
                if (Directory.Exists(current))
                {
                    dialog.SelectedPath = current;
                }

                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
                {
                    txtBatchSavePath.Text = dialog.SelectedPath;
                }
            }
        }

        private void BtnOpenBatchSavePath_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = GetEffectiveBatchSavePath();
                Directory.CreateDirectory(path);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(LanguageManager.Instance.GetString("Settings_Batch_OpenDirFailed", ex.Message), LanguageManager.Instance["Error"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnManageAutoVisit_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new AutoVisitManagerWindow(_settings.AutoVisitConfigs);
                win.Owner = this;
                if (win.ShowDialog() == true && win.Configs != null)
                {
                    _settings.AutoVisitConfigs = win.Configs;
                    SettingsService.Instance.Save(_settings);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error opening AutoVisitManagerWindow", ex);
            }
        }


        private void OnPanelHotkeyCommitted(string modifiers, string keyStr)
        {
            _settings.PanelHotkeyModifiers = modifiers;
            _settings.PanelHotkeyKey = keyStr;
            ValidatePanelHotkeyConflict();
            ValidateMainWindowHotkeyConflict();
            ValidateScreenshotHotkeyConflict();
        }

        private void OnMainWindowHotkeyCommitted(string modifiers, string keyStr)
        {
            _settings.MainWindowHotkeyModifiers = modifiers;
            _settings.MainWindowHotkeyKey = keyStr;
            ValidateMainWindowHotkeyConflict();
            ValidatePanelHotkeyConflict();
            ValidateScreenshotHotkeyConflict();
        }

        private void OnScreenshotHotkeyCommitted(string modifiers, string keyStr)
        {
            _settings.ScreenshotHotkeyModifiers = modifiers;
            _settings.ScreenshotHotkeyKey = keyStr;
            ValidateScreenshotHotkeyConflict();
            ValidatePanelHotkeyConflict();
            ValidateMainWindowHotkeyConflict();
        }

        private void BtnClearScreenshotHotkey_Click(object sender, RoutedEventArgs e)
        {
            _settings.ScreenshotHotkeyModifiers = "";
            _settings.ScreenshotHotkeyKey = "";
            txtScreenshotHotkey.Text = LanguageManager.Instance["None"];
            ValidateScreenshotHotkeyConflict();
            ValidatePanelHotkeyConflict();
            ValidateMainWindowHotkeyConflict();
        }

        private void ValidatePanelHotkeyConflict()
        {
            if (tbPanelHotkeyConflict == null) return;

            if (string.IsNullOrWhiteSpace(_settings?.PanelHotkeyKey))
            {
                tbPanelHotkeyConflict.Text = "";
                tbPanelHotkeyConflict.Visibility = Visibility.Collapsed;
                return;
            }

            var conflict = HotkeyService.CheckInternalConflict(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey, "Panel", null, _settings);
            if (conflict.HasConflict)
            {
                tbPanelHotkeyConflict.Text = conflict.ErrorMessage;
                tbPanelHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            if (!HotkeyService.Instance.TestGlobalHotkeyAvailability(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey, out string globalErr))
            {
                tbPanelHotkeyConflict.Text = globalErr ?? LanguageManager.Instance["Hotkey_Conflict_System"];
                tbPanelHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            tbPanelHotkeyConflict.Text = "";
            tbPanelHotkeyConflict.Visibility = Visibility.Collapsed;
        }

        private void ValidateMainWindowHotkeyConflict()
        {
            if (tbMainWindowHotkeyConflict == null) return;

            if (string.IsNullOrWhiteSpace(_settings?.MainWindowHotkeyKey))
            {
                tbMainWindowHotkeyConflict.Text = "";
                tbMainWindowHotkeyConflict.Visibility = Visibility.Collapsed;
                return;
            }

            var conflict = HotkeyService.CheckInternalConflict(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey, "MainWindow", null, _settings);
            if (conflict.HasConflict)
            {
                tbMainWindowHotkeyConflict.Text = conflict.ErrorMessage;
                tbMainWindowHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            if (!HotkeyService.Instance.TestGlobalHotkeyAvailability(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey, out string globalErr))
            {
                tbMainWindowHotkeyConflict.Text = globalErr ?? LanguageManager.Instance["Hotkey_Conflict_System"];
                tbMainWindowHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            tbMainWindowHotkeyConflict.Text = "";
            tbMainWindowHotkeyConflict.Visibility = Visibility.Collapsed;
        }

        private void ValidateScreenshotHotkeyConflict()
        {
            if (tbScreenshotHotkeyConflict == null) return;

            if (string.IsNullOrWhiteSpace(_settings?.ScreenshotHotkeyKey))
            {
                tbScreenshotHotkeyConflict.Text = "";
                tbScreenshotHotkeyConflict.Visibility = Visibility.Collapsed;
                return;
            }

            var conflict = HotkeyService.CheckInternalConflict(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey, "Screenshot", null, _settings);
            if (conflict.HasConflict)
            {
                tbScreenshotHotkeyConflict.Text = conflict.ErrorMessage;
                tbScreenshotHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            if (!HotkeyService.Instance.TestGlobalHotkeyAvailability(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey, out string globalErr))
            {
                tbScreenshotHotkeyConflict.Text = globalErr ?? LanguageManager.Instance["Hotkey_Conflict_System"];
                tbScreenshotHotkeyConflict.Visibility = Visibility.Visible;
                return;
            }

            tbScreenshotHotkeyConflict.Text = "";
            tbScreenshotHotkeyConflict.Visibility = Visibility.Collapsed;
        }

        private List<string> CheckAllHotkeyConflicts()
        {
            var conflicts = new List<string>();

            // 1. Panel vs MainWindow
            if (!string.IsNullOrWhiteSpace(_settings.PanelHotkeyKey) && !string.IsNullOrWhiteSpace(_settings.MainWindowHotkeyKey))
            {
                if (HotkeyService.AreHotkeysEqual(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey, _settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey))
                {
                    conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_PanelKey"].TrimEnd(':')}】与【{LanguageManager.Instance["Settings_Hotkey_MainWindowKey"].TrimEnd(':')}】({HotkeyService.FormatHotkey(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey)})");
                }
            }

            // 1b. Panel vs Screenshot
            if (!string.IsNullOrWhiteSpace(_settings.PanelHotkeyKey) && !string.IsNullOrWhiteSpace(_settings.ScreenshotHotkeyKey))
            {
                if (HotkeyService.AreHotkeysEqual(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey, _settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey))
                {
                    conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_PanelKey"].TrimEnd(':')}】与【{LanguageManager.Instance["Settings_Hotkey_ScreenshotKey"].TrimEnd(':')}】({HotkeyService.FormatHotkey(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey)})");
                }
            }

            // 1c. MainWindow vs Screenshot
            if (!string.IsNullOrWhiteSpace(_settings.MainWindowHotkeyKey) && !string.IsNullOrWhiteSpace(_settings.ScreenshotHotkeyKey))
            {
                if (HotkeyService.AreHotkeysEqual(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey, _settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey))
                {
                    conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_MainWindowKey"].TrimEnd(':')}】与【{LanguageManager.Instance["Settings_Hotkey_ScreenshotKey"].TrimEnd(':')}】({HotkeyService.FormatHotkey(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey)})");
                }
            }

            // 2. Panel vs Actions
            if (!string.IsNullOrWhiteSpace(_settings.PanelHotkeyKey) && _settings.Actions != null)
            {
                foreach (var action in _settings.Actions)
                {
                    if (!string.IsNullOrWhiteSpace(action.HotkeyKey) && HotkeyService.AreHotkeysEqual(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey, action.HotkeyModifiers, action.HotkeyKey))
                    {
                        conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_PanelKey"].TrimEnd(':')}】与动作【{action.Name}】({HotkeyService.FormatHotkey(action.HotkeyModifiers, action.HotkeyKey)})");
                    }
                }
            }

            // 3. MainWindow vs Actions
            if (!string.IsNullOrWhiteSpace(_settings.MainWindowHotkeyKey) && _settings.Actions != null)
            {
                foreach (var action in _settings.Actions)
                {
                    if (!string.IsNullOrWhiteSpace(action.HotkeyKey) && HotkeyService.AreHotkeysEqual(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey, action.HotkeyModifiers, action.HotkeyKey))
                    {
                        conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_MainWindowKey"].TrimEnd(':')}】与动作【{action.Name}】({HotkeyService.FormatHotkey(action.HotkeyModifiers, action.HotkeyKey)})");
                    }
                }
            }

            // 3b. Screenshot vs Actions
            if (!string.IsNullOrWhiteSpace(_settings.ScreenshotHotkeyKey) && _settings.Actions != null)
            {
                foreach (var action in _settings.Actions)
                {
                    if (!string.IsNullOrWhiteSpace(action.HotkeyKey) && HotkeyService.AreHotkeysEqual(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey, action.HotkeyModifiers, action.HotkeyKey))
                    {
                        conflicts.Add($"• 【{LanguageManager.Instance["Settings_Hotkey_ScreenshotKey"].TrimEnd(':')}】与动作【{action.Name}】({HotkeyService.FormatHotkey(action.HotkeyModifiers, action.HotkeyKey)})");
                    }
                }
            }

            // 4. Actions vs Actions
            if (_settings.Actions != null)
            {
                for (int i = 0; i < _settings.Actions.Count; i++)
                {
                    var a1 = _settings.Actions[i];
                    if (string.IsNullOrWhiteSpace(a1.HotkeyKey)) continue;

                    for (int j = i + 1; j < _settings.Actions.Count; j++)
                    {
                        var a2 = _settings.Actions[j];
                        if (string.IsNullOrWhiteSpace(a2.HotkeyKey)) continue;

                        if (HotkeyService.AreHotkeysEqual(a1.HotkeyModifiers, a1.HotkeyKey, a2.HotkeyModifiers, a2.HotkeyKey))
                        {
                            conflicts.Add($"• 动作【{a1.Name}】与动作【{a2.Name}】({HotkeyService.FormatHotkey(a1.HotkeyModifiers, a1.HotkeyKey)})");
                        }
                    }
                }
            }

            return conflicts;
        }
    }
}
