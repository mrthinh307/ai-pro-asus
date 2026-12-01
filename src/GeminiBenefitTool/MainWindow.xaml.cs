using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AsusApi;
using AsusApi.Api;
using AsusApi.Api.MemberCenter;
using AsusApi.Api.Redeem;
using AsusApi.Params.CountryParams;
using AsusMemberCenterModel.UserDataModel;
using Newtonsoft.Json.Linq;
using Win32Utils;

namespace GeminiBenefitTool
{
    public partial class MainWindow : Window
    {
        private SavedSsoSession _currentSession;
        private readonly Dictionary<string, JObject> _snProductInfoCache = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        private string _detectedEventKey = "Gemini_AI_Pro";
        private string _lastCheckedSn = string.Empty;
        private readonly DispatcherTimer _statusTimer;
        private System.Threading.CancellationTokenSource _snipeCts;
        private bool _isUiInitialized;
        private bool _redeemInProgress;
        private readonly RateLimitPolicy _rateLimit = new RateLimitPolicy();
        private readonly Random _retryRandom = new Random();

        public MainWindow()
        {
            InitializeComponent();

            _statusTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            Closed += (_, _) => _snipeCts?.Cancel();
            _statusTimer.Tick += (_, _) => RefreshSessionAndTokenUi();

            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _isUiInitialized = true;
            _currentSession = LocalSecureStore.LoadSession();
            RefreshEndpointHint();
            RefreshSessionAndTokenUi();
            _statusTimer.Start();

            AppendLog("Standalone desktop initialized. International gateway connection enabled.");
            if (_currentSession != null && !string.IsNullOrWhiteSpace(_currentSession.Ticket))
            {
                AppendLog($"Account session restored from local DPAPI storage: {MaskEmail(_currentSession.Email)}");
            }

            string[] cmdArgs = Environment.GetCommandLineArgs();
            for (int i = 0; i < cmdArgs.Length - 2; i++)
            {
                if (string.Equals(cmdArgs[i], "--autosnipe", StringComparison.OrdinalIgnoreCase))
                {
                    SnTextBox.Text = cmdArgs[i + 1].Trim().ToUpperInvariant();
                    CnTextBox.Text = cmdArgs[i + 2].Trim().ToUpperInvariant();
                    AutoOpenBrowserCheck.IsChecked = true;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        CheckEligibilityBtn_Click(this, new RoutedEventArgs());
                        AutoSnipeBtn_Click(this, new RoutedEventArgs());
                    }), DispatcherPriority.ApplicationIdle);
                    break;
                }
            }
        }

        private void RegionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            if (RegionCombo.SelectedItem is ComboBoxItem item && item.Tag is string regionTag)
            {
                RegionCode.StandaloneSetRegion(regionTag);
                RefreshEndpointHint();
                AppendLog($"Region switched to [{regionTag}]. Gateway: {RegionCode.CurrentRegion?.AscApiURL}");
            }
        }

        private void RefreshEndpointHint()
        {
            string url = RegionCode.CurrentRegion?.AscApiURL ?? "https://asc-appservice-01.asus.com:8020/api";
            EndpointHintText.Text = $"Gateway: {url}  |  Locale: {RegionCode.Current}";
        }

        private void RefreshSessionAndTokenUi()
        {
            if (_currentSession != null && !string.IsNullOrWhiteSpace(_currentSession.Ticket))
            {
                string displayUser = !string.IsNullOrWhiteSpace(_currentSession.Email)
                    ? _currentSession.Email
                    : (!string.IsNullOrWhiteSpace(_currentSession.NickName) ? _currentSession.NickName : "Valid session ticket loaded");

                AccountStatusText.Text = $"Account: {displayUser}";
                AccountStatusText.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
                AccountSubText.Text = $"Ticket hash: {LocalSecureStore.ComputeShortHash(_currentSession.Ticket)}  |  Saved: {_currentSession.SavedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";

                var cachedTok = LocalSecureStore.LoadValidMemberToken(_currentSession.Ticket);
                if (cachedTok != null)
                {
                    TimeSpan rem = cachedTok.ExpiresAtUtc - DateTimeOffset.UtcNow;
                    int mins = Math.Max(0, (int)rem.TotalMinutes);
                    int secs = Math.Max(0, rem.Seconds);
                    TokenCacheBadge.Background = new SolidColorBrush(Color.FromRgb(6, 78, 59));
                    TokenCacheBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
                    TokenCacheBadgeText.Text = $"Token valid ({mins:D2}:{secs:D2})";
                }
                else
                {
                    TokenCacheBadge.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                    TokenCacheBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                    TokenCacheBadgeText.Text = "Token: fetched on demand";
                }
            }
            else
            {
                AccountStatusText.Text = "Account: Not signed in (step 1 requires no login)";
                AccountStatusText.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                AccountSubText.Text = "Sign in to your ASUS account only for redemption in step 3";
                TokenCacheBadge.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                TokenCacheBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                TokenCacheBadgeText.Text = "Token: not cached";
            }
        }

        private async Task<JObject> GetOrFetchProductInfoAsync(string cleanSn)
        {
            if (_snProductInfoCache.TryGetValue(cleanSn, out JObject cachedInfo) && cachedInfo != null)
            {
                return cachedInfo;
            }

            AppendLog($"Looking up model and registration details for SN [{MaskSn(cleanSn)}]...");
            JObject info = await ApiUtils.GetProductInfoBySNApi(cleanSn);
            string detectedModel = info?["model"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(detectedModel))
            {
                _snProductInfoCache[cleanSn] = info;
            }
            return info;
        }

        private async Task<string> ResolveDeviceModelAsync(string cleanSn, string manualModel)
        {
            // Always query/check official product database for cleanSn FIRST so switching SN never reuses a stale ModelTextBox value!
            JObject info = await GetOrFetchProductInfoAsync(cleanSn);
            string detectedModel = info?["model"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(detectedModel))
            {
                ModelTextBox.Text = detectedModel;
                string regCusId = info?["cus_id"]?.ToString()?.Trim() ?? "";
                string regDate = info?["register_date"]?.ToString();
                if (string.IsNullOrWhiteSpace(regDate)) regDate = info?["purchase_date"]?.ToString() ?? "Registered";
                ResolvedOwnerHint.Text = !string.IsNullOrWhiteSpace(regCusId)
                    ? $"Model: {detectedModel} | Registered (CusID={regCusId})"
                    : $"Model: {detectedModel} (Registered: {regDate})";
                AppendLog($"SN [{MaskSn(cleanSn)}] resolved: Model={detectedModel} | Registered CusID={regCusId}");
                return detectedModel;
            }

            if (!string.IsNullOrWhiteSpace(manualModel))
            {
                string fallback = manualModel.Trim().ToUpperInvariant();
                ResolvedOwnerHint.Text = $"No product record found. Using manual model: {fallback}";
                return fallback;
            }

            ResolvedOwnerHint.Text = "Model not detected. Check SN for 0/O mistakes or enter the model manually.";
            return string.Empty;
        }

        private void ClearRedeemUrlDisplay()
        {
            if (!_isUiInitialized) return;
            RedeemUrlBox.Text = string.Empty;
            CopyUrlBtn.IsEnabled = false;
            OpenBrowserBtn.IsEnabled = false;
        }

        private void SnTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            string curSn = (SnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            if (!string.Equals(curSn, _lastCheckedSn, StringComparison.OrdinalIgnoreCase))
            {
                ModelTextBox.Text = string.Empty;
                ResolvedOwnerHint.Text = "Model details appear after lookup";
                SetEligibilityBadge("Not checked", Color.FromRgb(30, 41, 59), Color.FromRgb(148, 163, 184));
                ClearRedeemUrlDisplay();
            }
        }

        private void CnTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            ClearRedeemUrlDisplay();
        }

        private async void CheckEligibilityBtn_Click(object sender, RoutedEventArgs e)
        {
            string cleanSn = (SnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            _lastCheckedSn = cleanSn;
            SnTextBox.Text = cleanSn;
            ClearRedeemUrlDisplay();

            if (cleanSn.Length < 10)
            {
                MessageBox.Show(this, "Enter a valid device serial number (10, 12, or 15 letters/digits).", "Check Input", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SetBusyState(true);
            SetEligibilityBadge("Checking...", Color.FromRgb(30, 58, 138), Color.FromRgb(147, 197, 253));

            try
            {
                string model = await ResolveDeviceModelAsync(cleanSn, ModelTextBox.Text);
                if (string.IsNullOrWhiteSpace(model))
                {
                    SetEligibilityBadge("Model required", Color.FromRgb(120, 53, 15), Color.FromRgb(253, 230, 138));
                    ActivitySummaryText.Text = "Model lookup failed. Enter the model manually and try again.";
                    return;
                }

                AppendLog($"Checking promotions without sign-in: CommonValidate (Model={model}, SN={MaskSn(cleanSn)})...");
                var validateApi = new CommonValidate(cleanSn, model, "MyASUS");
                JObject resp = await ApiUtility.GetJObjectResults(validateApi);

                int result = resp?["Result"]?.Value<int>() ?? 0;
                var eventsArr = resp?["Events"] as JArray;

                if (result != 1 || eventsArr == null || eventsArr.Count == 0)
                {
                    string exMsg = resp?["Exception"]?.ToString() ?? "No available promotions";
                    SetEligibilityBadge($"No promotions (Result={result})", Color.FromRgb(69, 10, 10), Color.FromRgb(252, 165, 165));
                    ActivitySummaryText.Text = $"Lookup complete: Result={result}, details: {exMsg}";
                    AppendLog($"Activity list returned Result={result}, Exception={exMsg}");
                    return;
                }

                var eventKeys = eventsArr.Select(x => x?["EventKey"]?.ToString() ?? "?").ToList();
                AppendLog($"Found {eventsArr.Count} promotions: {string.Join(", ", eventKeys)}");

                JToken geminiNode = eventsArr.FirstOrDefault(x =>
                {
                    string ek = x?["EventKey"]?.ToString() ?? "";
                    return string.Equals(ek, "Gemini_AI_Pro", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(ek, "Google_AI_Plus", StringComparison.OrdinalIgnoreCase) ||
                           ek.IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           ek.IndexOf("Google_AI", StringComparison.OrdinalIgnoreCase) >= 0;
                });

                if (geminiNode != null)
                {
                    _detectedEventKey = geminiNode["EventKey"]?.ToString() ?? "Gemini_AI_Pro";
                    int redeemState = geminiNode["RedeemState"]?.Value<int>() ?? 0;
                    bool needCn = geminiNode["NeedCheckNumber"]?.Value<bool>() ?? true;
                    string startTime = geminiNode["StartTime"]?.ToString() ?? "";
                    string endTime = geminiNode["EndTime"]?.ToString() ?? "";
                    string existingUrl = geminiNode["RedeemCode"]?.ToString() ?? "";

                    if (!string.IsNullOrWhiteSpace(existingUrl))
                    {
                        RedeemUrlBox.Text = existingUrl;
                        CopyUrlBtn.IsEnabled = true;
                        OpenBrowserBtn.IsEnabled = true;
                    }
                    else
                    {
                        ClearRedeemUrlDisplay();
                    }

                    if (redeemState == 1)
                    {
                        SetEligibilityBadge("Eligible (State=1)", Color.FromRgb(6, 78, 59), Color.FromRgb(110, 231, 183));
                        ActivitySummaryText.Text =
                            $"Promotion [{_detectedEventKey}] is available for redemption!\n" +
                            $"Status: RedeemState=1  |  4-character CN required: {(needCn ? "Yes" : "No")}  |  Valid: {startTime} ~ {endTime}";
                    }
                    else if (redeemState == 2)
                    {
                        SetEligibilityBadge("Redeemed (State=2)", Color.FromRgb(120, 53, 15), Color.FromRgb(253, 230, 138));
                        ActivitySummaryText.Text =
                            $"Promotion [{_detectedEventKey}] has already been redeemed (RedeemState=2)." +
                            (!string.IsNullOrWhiteSpace(existingUrl) ? $"\nThe previous redemption link has been filled in below." : $" Valid: {startTime} ~ {endTime}");
                    }
                    else
                    {
                        SetEligibilityBadge($"State={redeemState}", Color.FromRgb(30, 41, 59), Color.FromRgb(203, 213, 225));
                        ActivitySummaryText.Text =
                            $"Found [{_detectedEventKey}], RedeemState={redeemState}, Valid: {startTime} ~ {endTime}";
                    }
                }
                else
                {
                    SetEligibilityBadge("No Gemini Pro offer", Color.FromRgb(120, 53, 15), Color.FromRgb(253, 230, 138));
                    ActivitySummaryText.Text = $"This device has these promotions, but not Gemini_AI_Pro: {string.Join(", ", eventKeys)}";
                }
            }
            catch (Exception ex)
            {
                bool isEmptyJson = ex.Message != null && (ex.Message.Contains("input") || ex.Message.Contains("JSON"));
                if (isEmptyJson)
                {
                    SetEligibilityBadge("No matching offer", Color.FromRgb(120, 53, 15), Color.FromRgb(253, 230, 138));
                    ActivitySummaryText.Text = "No available promotion matches this SN and model. Check both values.";
                    AppendLog("Lookup complete: no promotions returned. Check the SN and model.");
                }
                else
                {
                    SetEligibilityBadge("Lookup failed", Color.FromRgb(127, 29, 29), Color.FromRgb(252, 165, 165));
                    ActivitySummaryText.Text = "Lookup error: " + ex.Message;
                    AppendLog("Eligibility lookup failed: " + ex.Message);
                }
            }
            finally
            {
                SetBusyState(false);
            }
        }

        private void WebLoginBtn_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SsoLoginWindow { Owner = this };
            if (dlg.ShowDialog() == true && dlg.CompletedSession != null)
            {
                _currentSession = dlg.CompletedSession;
                LocalSecureStore.SaveSession(_currentSession);
                RefreshSessionAndTokenUi();
                AppendLog($"ASUS sign-in succeeded. Account [{MaskEmail(_currentSession.Email)}] saved locally with DPAPI encryption.");
            }
        }

        private void ManualSessionBtn_Click(object sender, RoutedEventArgs e)
        {
            ManualSessionPanel.Visibility = ManualSessionPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (ManualSessionPanel.Visibility == Visibility.Visible && _currentSession != null)
            {
                ManualEmailBox.Text = _currentSession.Email;
                ManualCusIdBox.Text = _currentSession.CusId;
                ManualTicketBox.Text = _currentSession.Ticket;
            }
        }

        private async void SaveManualSessionBtn_Click(object sender, RoutedEventArgs e)
        {
            string ticket = (ManualTicketBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(ticket))
            {
                MessageBox.Show(this, "Paste a valid SSO ticket.", "Information", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string email = (ManualEmailBox.Text ?? string.Empty).Trim();
            string cusId = (ManualCusIdBox.Text ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(cusId))
            {
                try
                {
                    AppendLog("Fetching account details using the ticket...");
                    var ud = await AsusSsoLoginManager.StandaloneQueryUserDataAsync(ticket);
                    if (ud != null)
                    {
                        if (string.IsNullOrWhiteSpace(cusId)) cusId = ud.CUSID ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(email)) email = !string.IsNullOrWhiteSpace(ud.Email) ? ud.Email : (ud.LoginAccount ?? string.Empty);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog("Optional profile lookup failed: " + ex.Message);
                }
            }

            _currentSession = new SavedSsoSession
            {
                Ticket = ticket,
                Email = email,
                CusId = cusId,
                SavedAtUtc = DateTimeOffset.UtcNow
            };
            LocalSecureStore.SaveSession(_currentSession);
            ManualSessionPanel.Visibility = Visibility.Collapsed;
            RefreshSessionAndTokenUi();
            AppendLog("Manual session ticket saved and activated.");
        }

        private void ClearTokenBtn_Click(object sender, RoutedEventArgs e)
        {
            LocalSecureStore.ClearMemberToken();
            StandaloneRuntime.CachedMemberToken = string.Empty;
            RefreshSessionAndTokenUi();
            AppendLog("Local MemberToken cache cleared.");
        }

        private void LogoutBtn_Click(object sender, RoutedEventArgs e)
        {
            _currentSession = null;
            LocalSecureStore.ClearSession();
            StandaloneRuntime.CachedMemberToken = string.Empty;
            LoginData.GetInstance().ClearData();
            RefreshSessionAndTokenUi();
            AppendLog("Signed out and cleared the local DPAPI session cache.");
        }

        private async void RedeemBtn_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteRedeemCoreAsync(silentOn429: false);
        }

        private async void AutoSnipeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_snipeCts != null)
            {
                AutoSnipeBtn.Content = "Stopping...";
                AutoSnipeBtn.IsEnabled = false;
                AppendLog("Stopping auto retry; any in-flight request must finish first.");
                _snipeCts.Cancel();
                return;
            }

            if (_redeemInProgress) return;
            string cleanSn = (SnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            string cleanCn = (CnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            SnTextBox.Text = cleanSn;
            CnTextBox.Text = cleanCn;

            if (cleanSn.Length < 10 || string.IsNullOrWhiteSpace(cleanCn))
            {
                MessageBox.Show(this, "Enter the device serial number (SN) and 4-character verification code (CN).", "Check Input", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_currentSession == null || string.IsNullOrWhiteSpace(_currentSession.Ticket))
            {
                MessageBox.Show(this, "Sign in to your ASUS account in step 2 first.", "Sign-in Required", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            using var loopCts = new CancellationTokenSource();
            _snipeCts = loopCts;
            var ct = loopCts.Token;
            AutoSnipeBtn.Content = "⏹ Stop retry";
            SetBusyState(false);
            AppendLog("Auto retry enabled. HTTP 429 respects Retry-After and 15-120s backoff with jitter. Business errors stop the loop.");

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Apply cooldown before selecting a token window, including after stop/start.
                    await _rateLimit.WaitAsync(ct);
                    bool hasLiveJwt = _currentSession != null &&
                                      LocalSecureStore.LoadValidMemberToken(_currentSession.Ticket) != null;
                    if (!hasLiveJwt)
                    {
                        DateTime now = DateTime.Now;
                        DateTime nextSlot = ComputeNextMemberTokenWindow(now, _retryRandom);
                        AppendLog($"[Waiting for token window] Next attempt at {nextSlot:HH:mm:ss}; no requests while waiting.");
                        await Task.Delay(nextSlot - now, ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (await ExecuteRedeemCoreAsync(silentOn429: true, cancellationToken: ct)) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                AppendLog("Auto retry stopped by user.");
            }
            finally
            {
                _snipeCts = null;
                AutoSnipeBtn.Content = "⚡ Auto retry (:05/:35)";
                AutoSnipeBtn.IsEnabled = true;
                SetBusyState(false);
            }
        }

        private static DateTime ComputeNextMemberTokenWindow(DateTime now, Random rng)
        {
            var baseHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            // Focused dense coverage across :04:56~:06:15 and :34:56~:36:15 (no mid-cycle 5-min probes)
            var baseMinuteOffsets = new[] { 4, 34 };
            var secFromBaseMinute = new[] { 56, 60, 64, 69, 74, 80, 86, 93, 100, 107, 114, 120, 125, 130, 135 };

            for (int hourOffset = 0; hourOffset <= 1; hourOffset++)
            {
                DateTime hourStart = baseHour.AddHours(hourOffset);
                foreach (int baseMin in baseMinuteOffsets)
                {
                    DateTime winBase = hourStart.AddMinutes(baseMin);
                    foreach (int deltaSec in secFromBaseMinute)
                    {
                        DateTime candidate = winBase.AddSeconds(deltaSec);
                        if (candidate > now.AddSeconds(1.2))
                        {
                            // Add 200~1200ms jitter to avoid multi-client thundering herd
                            return candidate.AddMilliseconds(rng.Next(200, 1200));
                        }
                    }
                }
            }
            return baseHour.AddHours(1).AddMinutes(4).AddSeconds(56).AddMilliseconds(rng.Next(200, 1200));
        }

        private async Task<bool> ExecuteRedeemCoreAsync(bool silentOn429, CancellationToken cancellationToken = default)
        {
            if (_redeemInProgress || (!silentOn429 && _snipeCts != null)) return true;
            bool startAutoSnipe = false;
            string cleanSn = (SnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            string cleanCn = (CnTextBox.Text ?? string.Empty).Trim().ToUpperInvariant();
            SnTextBox.Text = cleanSn;
            CnTextBox.Text = cleanCn;

            if (cleanSn.Length < 10)
            {
                if (!silentOn429) MessageBox.Show(this, "Enter a valid device serial number (SN).", "Check Input", MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }
            if (string.IsNullOrWhiteSpace(cleanCn))
            {
                if (!silentOn429) MessageBox.Show(this, "Enter the 4-character verification code (CN) from the device label.", "Check Input", MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }
            if (_currentSession == null || string.IsNullOrWhiteSpace(_currentSession.Ticket))
            {
                if (!silentOn429) MessageBox.Show(this, "Sign in to your ASUS account in step 2 first.", "Sign-in Required", MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }

            _redeemInProgress = true;
            SetBusyState(true);
            try
            {
                if (_rateLimit.RetryAtUtc > DateTimeOffset.UtcNow)
                {
                    AppendLog($"[HTTP 429 cooldown] No requests before {_rateLimit.RetryAtUtc.ToLocalTime():HH:mm:ss}.");
                    if (!silentOn429)
                    {
                        startAutoSnipe = true;
                        return false;
                    }
                }
                await _rateLimit.WaitAsync(cancellationToken);
                string model = await ResolveDeviceModelAsync(cleanSn, ModelTextBox.Text);
                if (string.IsNullOrWhiteSpace(model))
                {
                    if (!silentOn429) MessageBox.Show(this, "Model not detected. Enter the model name manually in the Model field.", "Model Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return true;
                }

                cancellationToken.ThrowIfCancellationRequested();
                // Populate LoginData context: A/B live test at 06:07:08 vs 06:07:14 proved CusID MUST be session's own CusId
                // (Passing productCusId causes immediate Result=99 and wastes rate-limit quota!)
                var loginData = LoginData.GetInstance();
                loginData.Ticket = _currentSession.Ticket;
                loginData.CusID = _currentSession.CusId ?? string.Empty;
                if (loginData.userData == null)
                {
                    loginData.userData = new UserData();
                }
                loginData.userData.Email = _currentSession.Email ?? string.Empty;

                // Step A: Reuse live 300s DPAPI cached MemberToken or perform single-shot fetch
                string memberToken = null;
                var cached = LocalSecureStore.LoadValidMemberToken(_currentSession.Ticket);
                if (cached != null)
                {
                    memberToken = cached.Token;
                    AppendLog("Using a valid cached MemberToken JWT (skipping /api/Member/Token).");
                }
                else
                {
                    AppendLog("No valid MemberToken cached. Requesting /api/Member/Token...");
                    var mtApi = new MemberToken(_currentSession.Ticket, "MyASUS");
                    await mtApi.Start();
                    memberToken = mtApi.GetToken();

                    if (string.IsNullOrWhiteSpace(memberToken))
                    {
                        var mtJson = mtApi.GetData()?.ToString() ?? "Empty response";
                        AppendLog("MemberToken returned no valid token. Response: " + mtJson);
                        if (!silentOn429) MessageBox.Show(this, "No valid MemberToken received. The sign-in ticket may have expired; try signing in again.", "Token Request Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return true;
                    }

                    LocalSecureStore.SaveMemberToken(memberToken, _currentSession.Ticket, fallbackTtlSeconds: 285);
                    RefreshSessionAndTokenUi();
                    var jwtExp = LocalSecureStore.TryExtractJwtExpiryUtc(memberToken);
                    string expHint = jwtExp.HasValue ? jwtExp.Value.ToLocalTime().ToString("HH:mm:ss") : "about 5 minutes";
                    AppendLog($"MemberToken JWT received and encrypted on disk (expires at {expHint}).");
                }

                cancellationToken.ThrowIfCancellationRequested();
                // Step B: Single-shot CommonRedeem with session's own CusID (zero wasted retries on Result=99)
                string targetEventKey = string.IsNullOrWhiteSpace(_detectedEventKey) ? "Gemini_AI_Pro" : _detectedEventKey;
                StandaloneRuntime.CachedMemberToken = memberToken;

                AppendLog($"Submitting redemption request QueryCommonRedeem (Model={model}, SN={MaskSn(cleanSn)}, CN=****, Event={targetEventKey})...");
                JObject redeemResp = await ApiUtils.QueryCommonRedeem(model, cleanSn, targetEventKey, cleanCn);
                _rateLimit.Reset();
                AppendLog("Decrypted raw server response: " + (redeemResp != null ? redeemResp.ToString(Newtonsoft.Json.Formatting.None) : "null"));

                int result = redeemResp?["Result"]?.Value<int>() ?? -999;
                string redeemCodeUrl = redeemResp?["RedeemCode"]?.ToString() ?? string.Empty;
                string errText = redeemResp?["Exception"]?.ToString() ?? string.Empty;

                if (result == 1 && !string.IsNullOrWhiteSpace(redeemCodeUrl))
                {
                    RedeemUrlBox.Text = redeemCodeUrl;
                    CopyUrlBtn.IsEnabled = true;
                    OpenBrowserBtn.IsEnabled = true;

                    try
                    {
                        string saveFile = System.IO.Path.Combine(StandaloneRuntime.GetDataDir(), "redeemed_links.txt");
                        System.IO.File.AppendAllText(saveFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] SN={cleanSn} | Model={model} | URL={redeemCodeUrl}{Environment.NewLine}");
                    }
                    catch { }

                    AppendLog("Redemption succeeded! Google One offer link received and saved to data\\redeemed_links.txt.");

                    if (AutoOpenBrowserCheck.IsChecked == true)
                    {
                        OpenUrlInBrowser(redeemCodeUrl);
                    }
                    else
                    {
                        MessageBox.Show(this, "Redemption succeeded! Your activation link is shown below and saved to data\\redeemed_links.txt. Use Copy link or Open in browser.", "Redemption Successful", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    return true;
                }
                else
                {
                    string hint = MapRedeemResultHint(result);
                    AppendLog($"Redemption API returned Result={result} ({hint}) | Exception={errText}");
                    AppendLog("Auto retry stopped: this is a business response, not an HTTP 429. Check the response before retrying manually.");
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (RateLimitException ex)
            {
                var delay = _rateLimit.RegisterLimit(DateTimeOffset.UtcNow, ex.RetryAtUtc, _retryRandom.Next(0, 3001));
                AppendLog($"{ex.Message}. Waiting at least {delay.TotalSeconds:F1}s; next allowed request at {_rateLimit.RetryAtUtc.ToLocalTime():HH:mm:ss}.");
                startAutoSnipe = !silentOn429;
                return false;
            }
            catch (Exception ex)
            {
                AppendLog("Redemption request failed; automatic retries stopped: " + ex.Message);
                if (!silentOn429) MessageBox.Show(this, "Request failed:\n" + ex.Message, "Request Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return true;
            }
            finally
            {
                StandaloneRuntime.CachedMemberToken = string.Empty;
                _redeemInProgress = false;
                SetBusyState(false);
                // Start only after cleanup; calling the toggle while running would stop it.
                if (startAutoSnipe && _snipeCts == null)
                {
                    AppendLog("HTTP 429 cooldown active; enabling auto retry (:05/:35).");
                    AutoSnipeBtn_Click(this, new RoutedEventArgs());
                }
            }
        }

        private void CopyUrlBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(RedeemUrlBox.Text))
            {
                Clipboard.SetText(RedeemUrlBox.Text);
                AppendLog("Redemption link copied to the clipboard.");
            }
        }

        private void OpenBrowserBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(RedeemUrlBox.Text))
            {
                OpenUrlInBrowser(RedeemUrlBox.Text);
            }
        }

        private void OpenUrlInBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                AppendLog("Redemption page opened in the default browser.");
            }
            catch (Exception ex)
            {
                AppendLog("Could not open the browser: " + ex.Message);
            }
        }

        private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
        {
            LogBox.Clear();
        }

        private void SetBusyState(bool busy)
        {
            busy = busy || _redeemInProgress || _snipeCts != null;
            SnTextBox.IsEnabled = !busy;
            CnTextBox.IsEnabled = !busy;
            ModelTextBox.IsEnabled = !busy;
            ManualSessionBtn.IsEnabled = !busy;
            ManualSessionPanel.IsEnabled = !busy;
            ClearTokenBtn.IsEnabled = !busy;
            LogoutBtn.IsEnabled = !busy;
            CheckEligibilityBtn.IsEnabled = !busy;
            WebLoginBtn.IsEnabled = !busy;
            RedeemBtn.IsEnabled = !busy;
            RegionCombo.IsEnabled = !busy;
        }

        private void SetEligibilityBadge(string text, Color bg, Color fg)
        {
            EligibilityBadgeText.Text = text;
            EligibilityBadge.Background = new SolidColorBrush(bg);
            EligibilityBadgeText.Foreground = new SolidColorBrush(fg);
        }

        private void AppendLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
            LogBox.AppendText(line);
            LogBox.ScrollToEnd();
        }

        private static string MapRedeemResultHint(int code)
        {
            return code switch
            {
                1 => "Success",
                20 => "No eligible promotion found or model mismatch",
                21 => "This device serial number has already been redeemed",
                22 => "Promotion quota reached or promotion ended",
                25 => "Verification code (CN) mismatch; check the device label",
                _ => "Check the server response for details"
            };
        }

        private static string MaskSn(string sn)
        {
            if (string.IsNullOrEmpty(sn) || sn.Length <= 6) return "***";
            return sn.Substring(0, 3) + new string('*', sn.Length - 6) + sn.Substring(sn.Length - 3);
        }

        private static string MaskEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return "(No email provided)";
            int at = email.IndexOf('@');
            if (at <= 2) return "***" + (at >= 0 ? email.Substring(at) : "");
            return email.Substring(0, 2) + "***" + email.Substring(at);
        }
    }
}
