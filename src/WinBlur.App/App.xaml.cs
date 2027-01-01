using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinBlur.App.Helpers;
using WinBlur.App.Model;
using WinBlur.Shared;
using Windows.ApplicationModel;
using AppInstance = Microsoft.Windows.AppLifecycle.AppInstance;

namespace WinBlur.App
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        public static MainWindow Window { get; private set; }
        public static IntPtr WindowHandle { get; private set; }
        public static NewsBlurClient Client { get; set; }
        public static Settings Settings { get; set; }
        public static TestModeHelper TestModeHelper { get; private set; }

        private static int isSigningOut;
        public static bool IsSigningOut => isSigningOut != 0;
        private static bool TryBeginSignOut() => Interlocked.Exchange(ref isSigningOut, 1) == 0;
        public const string AuthenticationFailedParameter = "authFailed";

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            this.InitializeComponent();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            var appInstance = AppInstance.GetCurrent();
            var mainInstance = AppInstance.FindOrRegisterForKey("main");
            if (!mainInstance.IsCurrent)
            {
                await mainInstance.RedirectActivationToAsync(appInstance.GetActivatedEventArgs());
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return;
            }

            // Initialize global objects
            Window = new MainWindow();

            Settings = new Settings();
            await Settings.Initialize();
            Settings.UpdateAppTheme();

            Client = new NewsBlurClient();
            Client.AuthenticationFailed += OnAuthenticationFailed;

            TestModeHelper = new TestModeHelper();
            TestModeHelper.AddAccelerator(Window.RootFrame);

            if (Settings.LoginSaved || Client.HasValidSessionCookie())
            {
                Window.RootFrame.Navigate(typeof(MainPage), args.Arguments);
            }
            else
            {
                // Restart passes its arguments on the command line.
                bool authenticationFailed = Environment.GetCommandLineArgs().Contains(AuthenticationFailedParameter);
                Window.RootFrame.Navigate(typeof(LoginPage),
                    authenticationFailed ? AuthenticationFailedParameter : args.Arguments);
            }

            Window.Activate();

            WindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(Window);
            SetWindowIcon();
        }

        public static async Task TrySignOutAsync()
        {
            if (!TryBeginSignOut()) return;
            await SignOutAsync();
        }

        private static void OnAuthenticationFailed(object sender, EventArgs e)
        {
            // Several requests can fail at once; only the first one signs out.
            if (!TryBeginSignOut()) return;
            DispatcherQueue.GetForCurrentThread().TryEnqueue(async () => await SignOutAsync(authenticationFailed: true));
        }

        private static async Task SignOutAsync(bool authenticationFailed = false)
        {
            BackgroundTaskManager.UnregisterBackgroundTask();
            try
            {
                if (!NewsBlurOAuth.HasTokens)
                {
                    // We don't really care if this succeeds or not, because it just
                    // invalidates the cookie.
                    await Client.Logout();
                }
            }
            catch (Exception)
            {
            }

            // Clear credentials
            await NewsBlurOAuth.ClearAsync();
            Client.DeleteCookies();

            // Clear out settings
            Settings.DeleteSettings();
            Settings.ClearLoginCredentials();

            // Clear app badge
            BadgeHelper.UpdateNumericBadge(0);

            AppInstance.Restart(authenticationFailed ? AuthenticationFailedParameter : string.Empty);

            // Only reached if the restart failed. The next launch starts signed out.
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }

        private void SetWindowIcon()
        {
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(WindowHandle);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            appWindow.SetIcon(Path.Combine(Package.Current.InstalledLocation.Path, "Assets\\AppLogo.ico"));
        }
    }
}
