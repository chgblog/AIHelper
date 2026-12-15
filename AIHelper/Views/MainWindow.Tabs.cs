// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AIHelper.Models;
using AIHelper.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AIHelper.Views
{
    /// <summary>
    /// 多 AI 标签页管理：每个 AI 平台独立持有自己的 WebView2 实例，切换不重载、不覆盖问答结果；
    /// 并按设置自动关闭和释放空闲标签。
    /// </summary>
    public partial class MainWindow
    {
        // 空闲标签扫描周期（30 秒）
        private static readonly TimeSpan TabIdleSweepInterval = TimeSpan.FromSeconds(30);

        private sealed class AiTabSession
        {
            public string PlatformId { get; }
            public WebView2 WebView { get; set; }
            public Task<bool> InitTask { get; set; }
            public bool UsesProxy { get; set; }
            public string ProxyServer { get; set; }
            public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
            public int ActiveTaskCount { get; set; }
            public bool IsDisposed { get; set; }
            public bool IsInitialized => !IsDisposed && WebView?.CoreWebView2 != null;

            public AiTabSession(string platformId)
            {
                PlatformId = platformId;
            }
        }

        private sealed class TabTaskScope : IDisposable
        {
            private readonly MainWindow _owner;
            private readonly AiTabSession _session;
            private bool _disposed;

            public TabTaskScope(MainWindow owner, AiTabSession session)
            {
                _owner = owner;
                _session = session;
                if (_session != null)
                {
                    _session.ActiveTaskCount++;
                    _session.LastActivityUtc = DateTime.UtcNow;
                    _owner.RefreshAiTabBar();
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_session != null)
                {
                    if (_session.ActiveTaskCount > 0) _session.ActiveTaskCount--;
                    _session.LastActivityUtc = DateTime.UtcNow;
                    _owner.RefreshAiTabBar();
                    _owner.ScheduleImmediateSweepIfNeeded();
                }
            }
        }

        private readonly Dictionary<string, AiTabSession> _aiTabs = new Dictionary<string, AiTabSession>(StringComparer.Ordinal);
        private string _activeTabPlatformId;

        // 缓存直连与代理两套 WebView2 环境（不同 userDataFolder 可同时共存，无需反复销毁重建）
        private CoreWebView2Environment _directEnv;
        private Task<CoreWebView2Environment> _directEnvTask;
        private CoreWebView2Environment _proxyEnv;
        private Task<CoreWebView2Environment> _proxyEnvTask;
        private string _proxyEnvServer;

        private DispatcherTimer _tabIdleTimer;
        private bool _isSweepingTabs;

        /// <summary>
        /// 兼容现有单 WebView 调用方（如批量生图与页面预设），返回当前激活 AI 标签对应的 WebView2
        /// </summary>
        private WebView2 webView => GetActiveAiTabWebView();

        private WebView2 GetActiveAiTabWebView()
        {
            if (string.IsNullOrEmpty(_activeTabPlatformId)) return null;
            return _aiTabs.TryGetValue(_activeTabPlatformId, out var session) && !session.IsDisposed
                ? session.WebView
                : null;
        }

        private AiTabSession GetActiveAiTabSession()
        {
            if (string.IsNullOrEmpty(_activeTabPlatformId)) return null;
            return _aiTabs.TryGetValue(_activeTabPlatformId, out var session) && !session.IsDisposed
                ? session
                : null;
        }

        private IDisposable BeginTabTask(AiTabSession session)
        {
            return new TabTaskScope(this, session);
        }

        private void StartTabIdleTimer()
        {
            if (_tabIdleTimer != null) return;
            _tabIdleTimer = new DispatcherTimer
            {
                Interval = TabIdleSweepInterval
            };
            _tabIdleTimer.Tick += async (s, e) => await SweepIdleTabsAsync();
            _tabIdleTimer.Start();
        }

        private void StopTabIdleTimer()
        {
            if (_tabIdleTimer != null)
            {
                _tabIdleTimer.Stop();
                _tabIdleTimer = null;
            }
        }

        private void TouchActiveTab()
        {
            if (_isBrowserMode) return;
            var session = GetActiveAiTabSession();
            if (session != null)
            {
                session.LastActivityUtc = DateTime.UtcNow;
            }
        }

        private static void TouchTab(AiTabSession session)
        {
            if (session != null && !session.IsDisposed)
            {
                session.LastActivityUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// 获取或创建可复用的 CoreWebView2Environment（直连/代理各自缓存）
        /// </summary>
        private Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync(bool useProxy, string proxyServer)
        {
            string normalizedProxy = (proxyServer ?? "").Trim();
            if (!useProxy)
            {
                if (_directEnv != null) return Task.FromResult(_directEnv);
                if (_directEnvTask == null || _directEnvTask.IsFaulted || _directEnvTask.IsCanceled)
                {
                    _directEnvTask = CreateEnvironmentCoreAsync(false, "");
                }
                return _directEnvTask;
            }

            if (_proxyEnv != null && string.Equals(_proxyEnvServer, normalizedProxy, StringComparison.Ordinal))
            {
                return Task.FromResult(_proxyEnv);
            }

            if (_proxyEnvTask == null ||
                _proxyEnvTask.IsFaulted ||
                _proxyEnvTask.IsCanceled ||
                !string.Equals(_proxyEnvServer, normalizedProxy, StringComparison.Ordinal))
            {
                _proxyEnv = null;
                _proxyEnvServer = normalizedProxy;
                _proxyEnvTask = CreateEnvironmentCoreAsync(true, normalizedProxy);
            }
            return _proxyEnvTask;
        }

        private async Task<CoreWebView2Environment> CreateEnvironmentCoreAsync(bool useProxy, string proxyServer)
        {
            CoreWebView2EnvironmentOptions options = null;
            if (useProxy && !string.IsNullOrWhiteSpace(proxyServer))
            {
                options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = $"--proxy-server=\"{proxyServer}\""
                };
            }

            string userDataFolder = GetUserDataFolder(useProxy);
            CoreWebView2Environment env = null;
            const int maxRetries = 3;

            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                    break;
                }
                catch (System.Runtime.InteropServices.COMException ex) when (attempt < maxRetries)
                {
                    Logger.LogError($"WebView2 CreateAsync attempt {attempt} failed, retrying...", ex);
                    await Task.Delay(600 * attempt);
                }
                catch (Exception ex) when (attempt < maxRetries)
                {
                    System.Diagnostics.Debug.WriteLine($"CreateAsync attempt {attempt} failed: {ex.Message}");
                    await Task.Delay(600 * attempt);
                }
            }

            if (env == null)
            {
                try
                {
                    env = await CoreWebView2Environment.CreateAsync(null, null, options);
                }
                catch (Exception ex)
                {
                    Logger.LogError("WebView2 CreateAsync fallback also failed", ex);
                }
            }

            if (env != null)
            {
                if (useProxy)
                {
                    _proxyEnv = env;
                    _proxyEnvServer = proxyServer;
                }
                else
                {
                    _directEnv = env;
                }
            }

            return env;
        }

        /// <summary>
        /// 创建单个 AI 标签对应的 WebView2 控件并加入容器（默认隐藏，由可见性统一管理）
        /// </summary>
        private WebView2 CreateTabWebView(AiTabSession session)
        {
            var wv = new WebView2
            {
                Visibility = Visibility.Collapsed
            };
            wv.NavigationCompleted += (s, e) => TabWebView_NavigationCompleted(session, e);
            wv.NavigationStarting += (s, e) => TouchTab(session);
            wv.SourceChanged += (s, e) => TouchTab(session);
            wv.GotKeyboardFocus += (s, e) => TouchTab(session);
            wv.PreviewMouseDown += (s, e) => TouchTab(session);
            webViewContainer.Children.Add(wv);
            return wv;
        }

        private void TabWebView_NavigationCompleted(AiTabSession session, CoreWebView2NavigationCompletedEventArgs e)
        {
            TouchTab(session);
            if (_isBrowserMode || !string.Equals(_activeTabPlatformId, session?.PlatformId, StringComparison.Ordinal))
            {
                return;
            }

            if (e.IsSuccess)
                UpdateStatus(LanguageManager.Instance["Main_Status_PageLoadSuccess"]);
            else
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_PageLoadFailed", e.WebErrorStatus));
        }

        /// <summary>
        /// 确保指定 AI 平台对应的标签已创建并完成 CoreWebView2 初始化（若已存在则直接复用，绝不重载）
        /// </summary>
        private async Task<AiTabSession> EnsureTabSessionInitializedAsync(AiPlatform platform, bool navigateToInitialUrl = true)
        {
            if (platform == null || string.IsNullOrEmpty(platform.Id)) return null;

            bool needProxy = ShouldUseProxy(platform);
            string proxyServer = (_settings?.ProxyServer ?? "").Trim();

            if (_aiTabs.TryGetValue(platform.Id, out var existing) && !existing.IsDisposed)
            {
                bool proxyMatches = existing.UsesProxy == needProxy &&
                                    (!needProxy || string.Equals(existing.ProxyServer ?? "", proxyServer, StringComparison.Ordinal));
                if (proxyMatches)
                {
                    if (existing.IsInitialized)
                    {
                        TouchTab(existing);
                        return existing;
                    }
                    if (existing.InitTask != null)
                    {
                        bool ok = await existing.InitTask;
                        if (ok && existing.IsInitialized)
                        {
                            TouchTab(existing);
                            return existing;
                        }
                    }
                }
                else
                {
                    // 代理配置发生变化，需要重建该标签
                    CloseTabSession(platform.Id, refreshUi: false);
                }
            }

            var session = new AiTabSession(platform.Id)
            {
                UsesProxy = needProxy,
                ProxyServer = proxyServer,
                LastActivityUtc = DateTime.UtcNow
            };
            session.WebView = CreateTabWebView(session);
            _aiTabs[platform.Id] = session;

            UpdateTabVisibilities();
            RefreshAiTabBar();

            var initTcs = new TaskCompletionSource<bool>();
            session.InitTask = initTcs.Task;

            try
            {
                if (string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal) && !_isBrowserMode)
                {
                    UpdateStatus(LanguageManager.Instance["Main_Status_WaitingBrowser"]);
                }

                var env = await GetOrCreateEnvironmentAsync(needProxy, proxyServer);
                if (session.IsDisposed || session.WebView == null)
                {
                    initTcs.TrySetResult(false);
                    return null;
                }

                if (env != null)
                {
                    await session.WebView.EnsureCoreWebView2Async(env);
                }
                else
                {
                    await session.WebView.EnsureCoreWebView2Async(null);
                }

                if (session.IsDisposed || session.WebView?.CoreWebView2 == null)
                {
                    initTcs.TrySetResult(false);
                    return null;
                }

                initTcs.TrySetResult(true);
                TouchTab(session);
                UpdateTabVisibilities();
                RefreshAiTabBar();

                if (navigateToInitialUrl && !string.IsNullOrEmpty(platform.Url))
                {
                    string currentUrl = session.WebView.CoreWebView2.Source;
                    if (!IsSameSite(currentUrl, platform.Url))
                    {
                        session.WebView.CoreWebView2.Navigate(platform.Url);
                        if (string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal) && !_isBrowserMode)
                        {
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_NavigatedTo", platform.Name));
                        }
                    }
                }

                return session;
            }
            catch (Exception ex)
            {
                Logger.LogError($"WebView2 initialization failed for platform {platform.Name}", ex);
                if (string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal) && !_isBrowserMode)
                {
                    UpdateStatus(LanguageManager.Instance.GetString("Main_Status_WebView2InitFailed", ex.Message));
                }
                initTcs.TrySetResult(false);
                CloseTabSession(platform.Id, refreshUi: true);
                return null;
            }
        }

        /// <summary>
        /// 切换到指定 AI 平台标签：若该标签已加载则直接显示（保留原有问答状态与结果），否则按需初始化并加载。
        /// 切走的原标签保留在后台继续运行，不会被关闭或覆盖（除非配置了「非当前标签立即关闭」且无运行任务）。
        /// </summary>
        private async Task<AiTabSession> ActivatePlatformTabAsync(AiPlatform platform, bool persistSelection = false, bool waitForNavigation = false)
        {
            if (platform == null || string.IsNullOrEmpty(platform.Id)) return null;

            string previousPlatformId = _activeTabPlatformId;
            if (!string.IsNullOrEmpty(previousPlatformId) &&
                !string.Equals(previousPlatformId, platform.Id, StringComparison.Ordinal) &&
                _aiTabs.TryGetValue(previousPlatformId, out var prevSession))
            {
                // 从离开该标签这一刻起计算非当前标签的空闲时长
                TouchTab(prevSession);
            }

            _activeTabPlatformId = platform.Id;
            SyncPlatformSelectionControls(platform);

            if (persistSelection && _settings?.Platforms != null)
            {
                foreach (var p in _settings.Platforms) p.IsActive = (p.Id == platform.Id);
                _settings.ActivePlatformId = platform.Id;
                SettingsService.Instance.Save(_settings);
            }

            UpdateTabVisibilities();
            RefreshAiTabBar();

            // 若非当前标签配置为「立即关闭」，在后台异步检查是否可以立即释放刚刚切走的标签
            if (!string.IsNullOrEmpty(previousPlatformId) &&
                !string.Equals(previousPlatformId, platform.Id, StringComparison.Ordinal))
            {
                ScheduleImmediateSweepIfNeeded();
            }

            bool existedAndReady = _aiTabs.TryGetValue(platform.Id, out var existing) && existing.IsInitialized;
            var session = await EnsureTabSessionInitializedAsync(platform, navigateToInitialUrl: !waitForNavigation);
            if (session == null || !session.IsInitialized) return null;

            TouchTab(session);
            UpdateTabVisibilities();
            RefreshAiTabBar();

            if (waitForNavigation && !string.IsNullOrEmpty(platform.Url))
            {
                if (!IsSameSite(session.WebView.CoreWebView2.Source, platform.Url))
                {
                    if (string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal) && !_isBrowserMode)
                    {
                        UpdateStatus(LanguageManager.Instance.GetString("Main_Status_NavigatingTo", platform.Name));
                    }
                    await NavigateAndWaitAsync(session.WebView, platform.Url);
                }
            }
            else if (existedAndReady && string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal) && !_isBrowserMode)
            {
                UpdateStatus(LanguageManager.Instance["Main_Status_Ready"]);
            }

            return session;
        }

        private void SyncPlatformSelectionControls(AiPlatform platform)
        {
            if (cmbPlatforms == null || platform == null) return;
            var currentSelected = cmbPlatforms.SelectedItem as AiPlatform;
            if (currentSelected?.Id != platform.Id)
            {
                cmbPlatforms.SelectionChanged -= CmbPlatforms_SelectionChanged;
                cmbPlatforms.SelectedItem = _settings?.Platforms?.FirstOrDefault(p => p.Id == platform.Id) ?? platform;
                cmbPlatforms.SelectionChanged += CmbPlatforms_SelectionChanged;
            }
        }

        /// <summary>
        /// 统一更新所有 AI 标签 WebView2 与释放占位提示层的可见性
        /// </summary>
        private void UpdateTabVisibilities()
        {
            foreach (var kv in _aiTabs)
            {
                var session = kv.Value;
                if (session?.WebView == null || session.IsDisposed) continue;
                bool show = !_isBrowserMode && string.Equals(kv.Key, _activeTabPlatformId, StringComparison.Ordinal);
                session.WebView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }

            if (pnlTabReleasedOverlay != null)
            {
                bool activeTabLoaded = !_isBrowserMode &&
                                       !string.IsNullOrEmpty(_activeTabPlatformId) &&
                                       _aiTabs.TryGetValue(_activeTabPlatformId, out var activeSession) &&
                                       !activeSession.IsDisposed;
                bool showOverlay = !_isBrowserMode && !string.IsNullOrEmpty(_activeTabPlatformId) && !activeTabLoaded;
                pnlTabReleasedOverlay.Visibility = showOverlay ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 关闭并释放指定 AI 平台的 WebView2 实例以回收内存
        /// </summary>
        private bool CloseTabSession(string platformId, bool refreshUi = true)
        {
            if (string.IsNullOrEmpty(platformId)) return false;
            if (!_aiTabs.TryGetValue(platformId, out var session)) return false;

            _aiTabs.Remove(platformId);
            session.IsDisposed = true;

            var wv = session.WebView;
            session.WebView = null;

            if (wv != null)
            {
                try
                {
                    webViewContainer?.Children.Remove(wv);
                }
                catch { }
                try
                {
                    if (wv.CoreWebView2 != null)
                    {
                        wv.CoreWebView2.Stop();
                    }
                }
                catch { }
                try
                {
                    wv.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Error disposing WebView2 for platform {platformId}", ex);
                }
            }

            if (refreshUi)
            {
                UpdateTabVisibilities();
                RefreshAiTabBar();
            }
            return true;
        }

        /// <summary>
        /// 关闭并释放所有 AI 标签（窗口彻底退出时调用）
        /// </summary>
        private void CloseAllTabSessions()
        {
            foreach (var id in _aiTabs.Keys.ToList())
            {
                CloseTabSession(id, refreshUi: false);
            }
            _directEnv = null;
            _directEnvTask = null;
            _proxyEnv = null;
            _proxyEnvTask = null;
            _proxyEnvServer = null;
        }

        private bool IsTabRunningHostTask(AiTabSession session)
        {
            if (session == null || session.IsDisposed) return false;
            if (session.ActiveTaskCount > 0) return true;
            if (IsBatchImageRunning && string.Equals(_activeTabPlatformId, session.PlatformId, StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        private void ScheduleImmediateSweepIfNeeded()
        {
            if (_settings == null) return;
            int inactiveMin = AiTabLifecyclePolicy.NormalizeCloseMinutes(_settings.InactiveTabCloseMinutes);
            int allMin = AiTabLifecyclePolicy.NormalizeCloseMinutes(_settings.AllTabsCloseMinutes);
            if (inactiveMin == AppSettings.TabCloseImmediately || allMin == AppSettings.TabCloseImmediately)
            {
                _ = SweepIdleTabsAsync();
            }
        }

        /// <summary>
        /// 主窗口隐藏到托盘时触发（若「所有 AI 标签」设为立即关闭，则立刻释放无任务的标签）
        /// </summary>
        private void OnMainWindowHidden()
        {
            if (_settings == null) return;
            int allMin = AiTabLifecyclePolicy.NormalizeCloseMinutes(_settings.AllTabsCloseMinutes);
            int inactiveMin = AiTabLifecyclePolicy.NormalizeCloseMinutes(_settings.InactiveTabCloseMinutes);
            if (allMin == AppSettings.TabCloseImmediately || inactiveMin == AppSettings.TabCloseImmediately)
            {
                _ = SweepIdleTabsAsync(overrideMainWindowVisible: false);
            }
        }

        /// <summary>
        /// 定时或按事件扫描空闲 AI 标签，按设置关闭并释放无正在执行任务的标签
        /// </summary>
        private async Task SweepIdleTabsAsync(bool? overrideMainWindowVisible = null)
        {
            if (_isSweepingTabs || IsClosed || _settings == null || _aiTabs.Count == 0) return;
            _isSweepingTabs = true;
            try
            {
                int inactiveMin = _settings.InactiveTabCloseMinutes;
                int allMin = _settings.AllTabsCloseMinutes;
                bool isMainWindowVisible = overrideMainWindowVisible ?? (this.IsVisible && this.WindowState != WindowState.Minimized);
                DateTime nowUtc = DateTime.UtcNow;

                var snapshot = _aiTabs.Values.Where(s => s != null && !s.IsDisposed).ToList();
                var closedNames = new List<string>();

                foreach (var session in snapshot)
                {
                    if (session.IsDisposed) continue;
                    // 仍在初始化中的标签不关闭
                    if (session.InitTask != null && !session.InitTask.IsCompleted) continue;

                    bool isCurrent = !_isBrowserMode && string.Equals(session.PlatformId, _activeTabPlatformId, StringComparison.Ordinal);
                    bool hostBusy = IsTabRunningHostTask(session);

                    var state = new AiTabIdleState
                    {
                        PlatformId = session.PlatformId,
                        IsCurrent = isCurrent,
                        HasRunningTask = hostBusy,
                        LastActivityUtc = session.LastActivityUtc
                    };

                    if (!AiTabLifecyclePolicy.ShouldCloseTab(state, nowUtc, inactiveMin, allMin, isMainWindowVisible))
                    {
                        continue;
                    }

                    // 宿主侧空闲且达到关闭条件后，进一步检查页面内 AI 是否仍在流式生成回复
                    var platform = _settings.Platforms?.FirstOrDefault(p => p.Id == session.PlatformId);
                    if (session.IsInitialized)
                    {
                        bool pageGenerating = await _pageInjector.IsGeneratingAsync(session.WebView, platform?.InputSelector);
                        if (pageGenerating)
                        {
                            session.LastActivityUtc = DateTime.UtcNow;
                            continue;
                        }
                    }

                    // 异步检测期间可能又被切回或启动了新任务，关闭前再次复核
                    if (session.IsDisposed || IsTabRunningHostTask(session)) continue;
                    bool currentNow = !_isBrowserMode && string.Equals(session.PlatformId, _activeTabPlatformId, StringComparison.Ordinal);
                    bool visibleNow = overrideMainWindowVisible ?? (this.IsVisible && this.WindowState != WindowState.Minimized);
                    var recheck = new AiTabIdleState
                    {
                        PlatformId = session.PlatformId,
                        IsCurrent = currentNow,
                        HasRunningTask = false,
                        LastActivityUtc = session.LastActivityUtc
                    };
                    if (!AiTabLifecyclePolicy.ShouldCloseTab(recheck, DateTime.UtcNow, inactiveMin, allMin, visibleNow))
                    {
                        continue;
                    }

                    if (CloseTabSession(session.PlatformId, refreshUi: false))
                    {
                        string name = platform?.Name ?? session.PlatformId;
                        closedNames.Add(name);
                        Logger.LogInfo($"Auto-closed idle AI tab '{name}' (isCurrent={currentNow}, inactiveMin={inactiveMin}, allMin={allMin})");
                    }
                }

                if (closedNames.Count > 0)
                {
                    UpdateTabVisibilities();
                    RefreshAiTabBar();
                    if (!_isBrowserMode)
                    {
                        UpdateStatus(LanguageManager.Instance.GetString("Main_Status_TabReleased", string.Join(", ", closedNames)));
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in SweepIdleTabsAsync", ex);
            }
            finally
            {
                _isSweepingTabs = false;
            }
        }

        /// <summary>
        /// 重新渲染顶部 AI 标签栏（每个 AI 平台一个标签，显示加载/运行状态与手动关闭按钮）
        /// </summary>
        private void RefreshAiTabBar()
        {
            if (pnlAiTabs == null) return;

            pnlAiTabs.Children.Clear();
            if (_settings?.Platforms == null) return;

            var lm = LanguageManager.Instance;
            var activeBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#252538"));
            var inactiveBrush = Brushes.Transparent;
            var accentBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7c3aed"));
            var activeTextBrush = Brushes.White;
            var loadedTextBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#d0d0e0"));
            var unloadedTextBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8888a0"));
            var runningDotBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#f59e0b"));
            var loadedDotBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22c55e"));

            foreach (var platform in _settings.Platforms)
            {
                if (platform == null) continue;

                bool isActive = string.Equals(platform.Id, _activeTabPlatformId, StringComparison.Ordinal);
                bool isLoaded = _aiTabs.TryGetValue(platform.Id, out var session) && !session.IsDisposed;
                bool isBusy = isLoaded && IsTabRunningHostTask(session);

                var tabBorder = new Border
                {
                    Background = isActive ? activeBrush : inactiveBrush,
                    BorderBrush = isActive ? accentBrush : Brushes.Transparent,
                    BorderThickness = new Thickness(0, 0, 0, 2),
                    CornerRadius = new CornerRadius(4, 4, 0, 0),
                    Padding = new Thickness(10, 4, isLoaded && !isBusy ? 6 : 10, 4),
                    Margin = new Thickness(2, 2, 2, 0),
                    Cursor = Cursors.Hand,
                    Tag = platform
                };

                var contentPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };

                if (isBusy || isLoaded)
                {
                    var dot = new Ellipse
                    {
                        Width = 6,
                        Height = 6,
                        Fill = isBusy ? runningDotBrush : loadedDotBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0),
                        ToolTip = isBusy ? lm["Main_Tab_RunningTip"] : null
                    };
                    contentPanel.Children.Add(dot);
                }

                var titleBlock = new TextBlock
                {
                    Text = platform.Name,
                    Foreground = isActive ? activeTextBrush : (isLoaded ? loadedTextBrush : unloadedTextBrush),
                    FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                contentPanel.Children.Add(titleBlock);

                if (isLoaded && !isBusy)
                {
                    var closeBtn = new Button
                    {
                        Content = "×",
                        Width = 16,
                        Height = 16,
                        Margin = new Thickness(6, 0, 0, 0),
                        Padding = new Thickness(0),
                        FontSize = 11,
                        Background = Brushes.Transparent,
                        Foreground = unloadedTextBrush,
                        BorderThickness = new Thickness(0),
                        Cursor = Cursors.Hand,
                        Focusable = false,
                        ToolTip = lm["Main_Tab_CloseTip"],
                        VerticalContentAlignment = VerticalAlignment.Center,
                        HorizontalContentAlignment = HorizontalAlignment.Center
                    };
                    var capturedPlatform = platform;
                    closeBtn.Click += (s, e) =>
                    {
                        e.Handled = true;
                        if (IsBatchImageRunning) return;
                        if (_aiTabs.TryGetValue(capturedPlatform.Id, out var target) && !IsTabRunningHostTask(target))
                        {
                            CloseTabSession(capturedPlatform.Id, refreshUi: true);
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_TabReleased", capturedPlatform.Name));
                        }
                    };
                    contentPanel.Children.Add(closeBtn);
                }

                tabBorder.Child = contentPanel;
                var targetPlatform = platform;
                tabBorder.MouseLeftButtonDown += async (s, e) =>
                {
                    if (e.Handled || IsBatchImageRunning) return;
                    if (_isBrowserMode) SwitchToAiMode();
                    await ActivatePlatformTabAsync(targetPlatform, persistSelection: true);
                };

                pnlAiTabs.Children.Add(tabBorder);
            }
        }

        private async void BtnReloadActiveTab_Click(object sender, RoutedEventArgs e)
        {
            if (IsBatchImageRunning) return;
            var platform = _settings?.Platforms?.FirstOrDefault(p => p.Id == _activeTabPlatformId)
                        ?? _settings?.GetActivePlatform();
            if (platform != null)
            {
                await ActivatePlatformTabAsync(platform, persistSelection: false);
            }
        }

        /// <summary>
        /// 设置保存后同步所有已打开标签：清理已删除平台、重建代理配置已变更的标签、按新时长策略扫描空闲标签
        /// </summary>
        private async Task ReconcileTabsAfterSettingsSavedAsync()
        {
            var validPlatformMap = (_settings?.Platforms ?? new List<AiPlatform>())
                .Where(p => p != null && !string.IsNullOrEmpty(p.Id))
                .ToDictionary(p => p.Id, StringComparer.Ordinal);

            string newProxyServer = (_settings?.ProxyServer ?? "").Trim();
            if (_proxyEnv != null && !string.Equals(_proxyEnvServer ?? "", newProxyServer, StringComparison.Ordinal))
            {
                _proxyEnv = null;
                _proxyEnvTask = null;
                _proxyEnvServer = null;
            }

            foreach (var kv in _aiTabs.ToList())
            {
                string id = kv.Key;
                var session = kv.Value;
                if (IsTabRunningHostTask(session)) continue;

                if (!validPlatformMap.TryGetValue(id, out var platform))
                {
                    CloseTabSession(id, refreshUi: false);
                    continue;
                }

                bool needProxy = ShouldUseProxy(platform);
                bool proxyChanged = session.UsesProxy != needProxy ||
                                    (needProxy && !string.Equals(session.ProxyServer ?? "", newProxyServer, StringComparison.Ordinal));
                if (proxyChanged)
                {
                    CloseTabSession(id, refreshUi: false);
                }
            }

            var active = _settings?.GetActivePlatform();
            if (active != null)
            {
                _activeTabPlatformId = active.Id;
                SyncPlatformSelectionControls(active);
            }

            UpdateTabVisibilities();
            RefreshAiTabBar();

            if (!IsBatchImageRunning && !_isBrowserMode && active != null && !string.IsNullOrEmpty(active.Url))
            {
                await ActivatePlatformTabAsync(active, persistSelection: false);
            }

            await SweepIdleTabsAsync();
        }
    }
}
