using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using AsusApi;
using AsusApi.Api.MemberCenter;
using AsusApi.Params.CountryParams;
using Microsoft.Web.WebView2.Core;

namespace GeminiBenefitTool
{
    public partial class SsoLoginWindow : Window
    {
        private const string SignInEndpoint = "https://account.asus.com/signin.aspx";
        private const string CallbackPrefix = "https://asc-appservice-03.asus.com/res/LoginMyASUS/index.html";

        private bool _handledCallback;

        public SavedSsoSession CompletedSession { get; private set; }

        public SsoLoginWindow()
        {
            InitializeComponent();
            Loaded += SsoLoginWindow_Loaded;
        }

        private async void SsoLoginWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await InitAndNavigateAsync();
        }

        private async Task InitAndNavigateAsync()
        {
            try
            {
                _handledCallback = false;
                StatusText.Text = "Initializing Microsoft Edge WebView2...";

                string profileDir = Path.Combine(StandaloneRuntime.GetDataDir(), "webview2_profile");
                Directory.CreateDirectory(profileDir);

                var env = await CoreWebView2Environment.CreateAsync(null, profileDir,
                    new CoreWebView2EnvironmentOptions { Language = "en-US" });
                await LoginWebView.EnsureCoreWebView2Async(env);

                LoginWebView.CoreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
                LoginWebView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;

                NavigateToAsusSignIn();
            }
            catch (Exception ex)
            {
                StatusText.Text = "WebView2 initialization failed: " + ex.Message;
                MessageBox.Show(this,
                    "Unable to initialize the Microsoft Edge WebView2 runtime:\n" + ex.Message,
                    "WebView2 Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void NavigateToAsusSignIn()
        {
            if (LoginWebView.CoreWebView2 == null) return;

            // Keep the login page in English independently of the API gateway region.
            string langTwo = "us";

            string formBody = "site=" + langTwo +
                              "&login_panel=simply&AppID=app0000001&ReturnURL=" + CallbackPrefix;
            byte[] postBytes = Encoding.UTF8.GetBytes(formBody);

            var req = LoginWebView.CoreWebView2.Environment.CreateWebResourceRequest(
                SignInEndpoint,
                "POST",
                new MemoryStream(postBytes),
                "Content-Type: application/x-www-form-urlencoded");

            StatusText.Text = "Sign in to your ASUS account below...";
            LoginWebView.CoreWebView2.NavigateWithWebResourceRequest(req);
        }

        private async void CoreWebView2_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (_handledCallback || string.IsNullOrEmpty(e.Uri)) return;

            if (!e.Uri.StartsWith(CallbackPrefix, StringComparison.OrdinalIgnoreCase))
                return;

            e.Cancel = true;
            _handledCallback = true;
            StatusText.Text = "Sign-in callback received. Reading the ticket and syncing your profile...";

            try
            {
                var cookies = await LoginWebView.CoreWebView2.CookieManager.GetCookiesAsync(CallbackPrefix);
                var aticketCookie = cookies?.FirstOrDefault(c =>
                    string.Equals(c.Name, "aticket", StringComparison.OrdinalIgnoreCase));

                if (aticketCookie == null || string.IsNullOrWhiteSpace(aticketCookie.Value))
                {
                    var rootCookies = await LoginWebView.CoreWebView2.CookieManager.GetCookiesAsync("https://asus.com");
                    aticketCookie = rootCookies?.FirstOrDefault(c =>
                        string.Equals(c.Name, "aticket", StringComparison.OrdinalIgnoreCase));
                }

                string ticket = aticketCookie?.Value?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(ticket))
                {
                    _handledCallback = false;
                    StatusText.Text = "No valid sign-in ticket found. Refresh the page and try again.";
                    return;
                }

                string cusId = string.Empty;
                string email = string.Empty;
                string nick = string.Empty;

                try
                {
                    var ud = await AsusSsoLoginManager.StandaloneQueryUserDataAsync(ticket);
                    if (ud != null)
                    {
                        cusId = ud.CUSID ?? string.Empty;
                        email = !string.IsNullOrWhiteSpace(ud.Email) ? ud.Email : (ud.LoginAccount ?? string.Empty);
                        nick = ud.NickName ?? string.Empty;
                    }
                }
                catch (Exception udEx)
                {
                    // Even if user profile lookup has transient network issue, preserve valid ticket
                    StatusText.Text = "Ticket received (profile sync pending): " + udEx.Message;
                }

                CompletedSession = new SavedSsoSession
                {
                    Ticket = ticket,
                    CusId = cusId,
                    Email = email,
                    NickName = nick,
                    SavedAtUtc = DateTimeOffset.UtcNow
                };

                // Defer closing outside WebView2 COM event callback stack to prevent native reentrancy issues
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (LoginWebView?.CoreWebView2 != null)
                        {
                            LoginWebView.CoreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
                        }
                        DialogResult = true;
                        Close();
                    }
                    catch { }
                }));
            }
            catch (Exception ex)
            {
                _handledCallback = false;
                StatusText.Text = "Sign-in callback failed: " + ex.Message;
            }
        }

        private void ReloadButton_Click(object sender, RoutedEventArgs e)
        {
            _handledCallback = false;
            NavigateToAsusSignIn();
        }
    }
}
