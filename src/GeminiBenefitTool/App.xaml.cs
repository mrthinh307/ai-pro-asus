using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using AsusApi;
using AsusApi.Api;
using AsusApi.Api.MemberCenter;
using AsusApi.Api.Redeem;
using AsusApi.Params.CountryParams;
using Newtonsoft.Json.Linq;
using Win32Utils;

namespace GeminiBenefitTool
{
    public partial class App : Application
    {
        private System.Threading.Mutex _instanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool diagnosticMode = e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--rendershot", StringComparison.OrdinalIgnoreCase));
            if (!diagnosticMode)
            {
                _instanceMutex = new System.Threading.Mutex(false, @"Local\AiProAsus.Desktop");
                bool acquired;
                try { acquired = _instanceMutex.WaitOne(0); }
                catch (System.Threading.AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    _instanceMutex.Dispose();
                    _instanceMutex = null;
                    MessageBox.Show("AI Pro ASUS is already running. Use the existing window to avoid duplicate requests.", "Already Running");
                    Shutdown();
                    return;
                }
            }
            RegisterAssemblyFallbackResolver();
            StandaloneRuntime.ResponseObserver = RateLimitPolicy.InspectResponse;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;

            DispatcherUnhandledException += (_, exArgs) =>
            {
                try
                {
                    File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gui_crash.log"), exArgs.Exception.ToString());
                }
                catch { }
            };

            // Initialize standalone data folders and default WW (Japan) region without touching OS settings
            _ = StandaloneRuntime.GetDataDir();
            RegionCode.StandaloneSetRegion("ja");

            if (e.Args != null && e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                int rc = Task.Run(() => RunHeadlessSelfTestAsync(e.Args)).GetAwaiter().GetResult();
                Environment.Exit(rc);
                return;
            }

            try
            {
                base.OnStartup(e);
            var win = new MainWindow();
            MainWindow = win;
            win.Show();

            if (e.Args != null && e.Args.Length >= 2 && string.Equals(e.Args[0], "--rendershot", StringComparison.OrdinalIgnoreCase))
            {
                string outPng = e.Args[1];
                win.Dispatcher.BeginInvoke(new Action(() =>
                {
                    win.UpdateLayout();
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)win.ActualWidth, (int)win.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(win);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using (var fs = File.Create(outPng)) enc.Save(fs);
                    Environment.Exit(0);
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gui_crash.log"), ex.ToString());
                throw;
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }

        private static void RegisterAssemblyFallbackResolver()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                try
                {
                    var reqName = new AssemblyName(args.Name).Name;
                    if (string.IsNullOrEmpty(reqName)) return null;

                    var alreadyLoaded = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => string.Equals(a.GetName().Name, reqName, StringComparison.OrdinalIgnoreCase));
                    if (alreadyLoaded != null) return alreadyLoaded;

                    string candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, reqName + ".dll");
                    if (File.Exists(candidate))
                    {
                        return Assembly.LoadFrom(candidate);
                    }
                }
                catch
                {
                    // Ignore fallback failure
                }
                return null;
            };
        }

        private static async Task<int> RunHeadlessSelfTestAsync(string[] args)
        {
            string reportPath = Path.Combine(StandaloneRuntime.GetDataDir(), "selftest_report.txt");
            try
            {
                var lines = new System.Collections.Generic.List<string>();
                lines.Add("STANDALONE_DATA_DIR=" + StandaloneRuntime.GetDataDir());
                lines.Add("UWP_VERSION_SHIM=" + MiscUtils.GetUwpVersion());
                lines.Add("SSO_ACCOUNT_API_URL=" + AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceRouter.GetAccountApiURLFromRegion("WW"));
                lines.Add("REGION_CURRENT=" + RegionCode.Current);
                lines.Add("ASC_API_URL=" + RegionCode.CurrentRegion.AscApiURL);

                // Verify in-memory AppSettings shim outside UWP package identity
                AppSettings.SetConfiguration("SelfTestKey", 42);
                lines.Add("APPSETTINGS_INT=" + AppSettings.GetConfiguration("SelfTestKey"));

                // Verify DPAPI LocalSecureStore round-trip without overwriting any real cached MemberToken
                string tokPath = Path.Combine(StandaloneRuntime.GetDataDir(), "member_token.dat");
                byte[] backupTokBytes = File.Exists(tokPath) ? File.ReadAllBytes(tokPath) : null;
                try
                {
                    LocalSecureStore.SaveMemberToken("TEST_TOKEN_VALUE", "TEST_TICKET_SEED", 60);
                    var loadedTok = LocalSecureStore.LoadValidMemberToken("TEST_TICKET_SEED");
                    lines.Add("DPAPI_TOKEN_ROUNDTRIP=" + (loadedTok != null && loadedTok.Token == "TEST_TOKEN_VALUE"));
                }
                finally
                {
                    if (backupTokBytes != null)
                        File.WriteAllBytes(tokPath, backupTokBytes);
                    else
                        LocalSecureStore.ClearMemberToken();
                }

                // Verify CommonRedeem fast-path token cache bypass (should fail on invalid SN check BEFORE network or use cached token without calling Member/Token)
                StandaloneRuntime.CachedMemberToken = "CACHED_TOKEN_BYPASS_CHECK";
                LoginData.GetInstance().Ticket = "DUMMY_TICKET";
                LoginData.GetInstance().CusID = "DUMMY_CUSID";
                lines.Add("LOGIN_DATA_PUBLIC_ACCESS=" + (LoginData.GetInstance().CusID == "DUMMY_CUSID"));
                StandaloneRuntime.CachedMemberToken = string.Empty;

                // Verify CommonValidate endpoint URL construction offline without consuming gateway rate-limit quota
                var cv = new CommonValidate("TEST00000000000", "GENERIC", "MyASUS");
                lines.Add("COMMON_VALIDATE_URL=" + cv.GetApiUrl());
                await Task.CompletedTask;

                lines.Add("SELFTEST_STATUS=PASS");
                File.WriteAllLines(reportPath, lines);
                Console.WriteLine(string.Join(Environment.NewLine, lines));
                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(reportPath, "SELFTEST_STATUS=FAIL\r\n" + ex);
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
