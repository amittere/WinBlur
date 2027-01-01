using Microsoft.Security.Authentication.OAuth;
using Microsoft.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Credentials;
using Windows.Storage;

namespace WinBlur.Shared
{
    /// <summary>OAuth credentials shared by the foreground and background processes.</summary>
    public static class NewsBlurOAuth
    {
        // Register a public authorization-code client with NewsBlur. Do not put a client secret in the app.
        // NewsBlur ignores the port when matching loopback redirect URIs (RFC 8252 section 7.3).
        public static readonly string ClientId = "nBRKOtgkXO6Gt7QLvxtGrKxeTw2X9F70QWmr8Xx4";
        public static readonly Uri CallbackUri = new Uri("http://127.0.0.1/callback");
        public static readonly Uri AuthorizeUri = new Uri("https://www.newsblur.com/oauth/authorize");
        public static readonly Uri TokenUri = new Uri("https://www.newsblur.com/oauth/token");

        private const string Resource = "WinBlur.NewsBlurOAuth";
        private const string CredentialName = "tokens";

        private const long DefaultExpiresInSeconds = 3600;
        private const long MaxExpiresInSeconds = 10 * 365 * 24 * 60 * 60;

        private static readonly HttpClient tokenHttpClient = CreateTokenHttpClient();
        private static volatile OAuthTokens cachedTokens;

        private sealed class OAuthTokens
        {
            public OAuthTokens() { }

            public string AccessToken { get; set; }
            public string RefreshToken { get; set; }
            public DateTimeOffset ExpiresAt { get; set; }
        }

        public static bool HasTokens => cachedTokens != null;

        public static async Task<bool> HasSavedTokensAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cachedTokens != null) return true;

            using (await AcquireLockAsync(cancellationToken))
            {
                if (cachedTokens == null) cachedTokens = Load();
                return cachedTokens != null;
            }
        }

        private static OAuthTokens Load()
        {
            try
            {
                var credential = new PasswordVault().Retrieve(Resource, CredentialName);
                credential.RetrievePassword();
                return JsonConvert.DeserializeObject<OAuthTokens>(credential.Password);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is JsonException)
            {
                return null;
            }
        }

        private static void Save(OAuthTokens tokens)
        {
            new PasswordVault().Add(new PasswordCredential(Resource, CredentialName, JsonConvert.SerializeObject(tokens)));
        }

        private static HttpClient CreateTokenHttpClient()
        {
            // Do not forward authorization codes or refresh tokens to redirect targets.
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate });
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json; q=0.01");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.5");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; WOW64; Trident/7.0; rv:11.0) like Gecko");
            return client;
        }

        private static async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "newsblur-oauth.lock");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    await Task.Delay(100, cancellationToken);
                }
            }
        }

        private static async Task<OAuthTokens> RequestTokensAsync(
            TokenRequestParams request, string previousRefreshToken, CancellationToken cancellationToken)
        {
            var parameters = new Dictionary<string, string>
            {
                ["grant_type"] = request.GrantType,
                ["client_id"] = request.ClientId
            };

            if (request.GrantType == "authorization_code")
            {
                if (string.IsNullOrEmpty(request.Code) || string.IsNullOrEmpty(request.CodeVerifier) || request.RedirectUri == null)
                    throw new InvalidOperationException("NewsBlur authorization response is missing required exchange parameters.");

                parameters["code"] = request.Code;
                parameters["code_verifier"] = request.CodeVerifier;
                parameters["redirect_uri"] = request.RedirectUri.AbsoluteUri;
            }
            else if (request.GrantType == "refresh_token" && !string.IsNullOrEmpty(request.RefreshToken))
            {
                parameters["refresh_token"] = request.RefreshToken;
            }
            else
            {
                throw new InvalidOperationException("Unsupported NewsBlur token request.");
            }

            using var content = new FormUrlEncodedContent(parameters);
            using var response = await tokenHttpClient.PostAsync(TokenUri, content, cancellationToken);

            // A null result means NewsBlur no longer accepts the refresh token.
            if (request.GrantType == "refresh_token" &&
                response.StatusCode == HttpStatusCode.BadRequest &&
                IsInvalidGrant(await response.Content.ReadAsStringAsync(cancellationToken)))
            {
                return null;
            }
            response.EnsureSuccessStatusCode();

            try
            {
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var textReader = new StreamReader(stream);
                using var jsonReader = new JsonTextReader(textReader) { DateParseHandling = DateParseHandling.None };
                var root = await JObject.LoadAsync(jsonReader, cancellationToken);
                if (await jsonReader.ReadAsync(cancellationToken) ||
                    !root.TryGetValue("access_token", out var accessToken) ||
                    accessToken.Type != JTokenType.String ||
                    string.IsNullOrEmpty((string)accessToken) ||
                    !root.TryGetValue("token_type", out var tokenType) ||
                    tokenType.Type != JTokenType.String ||
                    !string.Equals((string)tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("NewsBlur returned an invalid token response.");
                }

                string refreshToken = previousRefreshToken;
                if (root.TryGetValue("refresh_token", out var refresh) &&
                    refresh.Type == JTokenType.String &&
                    !string.IsNullOrEmpty((string)refresh))
                {
                    refreshToken = (string)refresh;
                }

                long expiresIn = DefaultExpiresInSeconds;
                if (root.TryGetValue("expires_in", out var expiry) &&
                    expiry.Type == JTokenType.Integer)
                {
                    long seconds = (long)expiry;
                    if (seconds > 0)
                    {
                        expiresIn = Math.Min(seconds, MaxExpiresInSeconds);
                    }
                }

                return new OAuthTokens
                {
                    AccessToken = (string)accessToken,
                    RefreshToken = refreshToken,
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn)
                };
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("NewsBlur returned an invalid token response.");
            }
        }

        private static bool IsValidToken(OAuthTokens tokens)
        {
            return tokens != null && !string.IsNullOrEmpty(tokens.AccessToken) &&
                   tokens.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2);
        }

        private static bool IsInvalidGrant(string body)
        {
            try
            {
                return JObject.Parse(body)["error"]?.ToString() == "invalid_grant";
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// Returns null if not signed in, or if the token can't be refreshed.
        /// Pass the token NewsBlur rejected to force a refresh.
        /// </summary>
        public static async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default, string rejectedToken = null)
        {
            var tokens = cachedTokens;
            if (IsValidToken(tokens) && tokens.AccessToken != rejectedToken)
            {
                return tokens.AccessToken;
            }

            using (await AcquireLockAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Another process may have refreshed and rotated the saved token.
                cachedTokens = Load();

                if (IsValidToken(cachedTokens) && cachedTokens.AccessToken != rejectedToken)
                {
                    return cachedTokens.AccessToken;
                }
                if (cachedTokens == null || string.IsNullOrEmpty(cachedTokens.RefreshToken))
                {
                    return null;
                }

                var request = TokenRequestParams.CreateForRefreshToken(cachedTokens.RefreshToken);
                request.ClientId = ClientId;

                // Not cancellable: NewsBlur may already have rotated the refresh token.
                var refreshed = await RequestTokensAsync(request, cachedTokens.RefreshToken, CancellationToken.None);
                if (refreshed == null)
                {
                    return null;
                }
                cachedTokens = refreshed;
                Save(cachedTokens);

                return cachedTokens.AccessToken;
            }
        }

        public static async Task ClearAsync(CancellationToken cancellationToken = default)
        {
            using (await AcquireLockAsync(cancellationToken))
            {
                try
                {
                    var vault = new PasswordVault();
                    vault.Remove(vault.Retrieve(Resource, CredentialName));
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    // No saved OAuth credential.
                }
                cachedTokens = null;
            }
        }

        public static async Task SignInAsync(WindowId parentWindowId, CancellationToken cancellationToken)
        {
            using var listenerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Port 0 lets the OS choose a free port.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            Task callbackTask = null;
            try
            {
                var redirectUri = new UriBuilder(CallbackUri) { Port = ((IPEndPoint)listener.LocalEndpoint).Port }.Uri;
                callbackTask = CompleteLoopbackAsync(listener, redirectUri, listenerCancellation.Token);

                var request = AuthRequestParams.CreateForAuthorizationCodeRequest(ClientId, redirectUri);
                request.Scope = "read write";
                var authTask = OAuth2Manager.RequestAuthWithParamsAsync(parentWindowId, AuthorizeUri, request).AsTask(cancellationToken);

                if (await Task.WhenAny(authTask, callbackTask) == callbackTask) await callbackTask;
                var auth = await authTask;
                if (auth.Response == null)
                {
                    throw new InvalidOperationException("NewsBlur authorization was canceled or failed. Please try again.");
                }
                await callbackTask;

                var tokenRequest = TokenRequestParams.CreateForAuthorizationCodeRequest(auth.Response);
                var tokens = await RequestTokensAsync(tokenRequest, null, cancellationToken);

                using (await AcquireLockAsync(cancellationToken))
                {
                    Save(tokens);
                    cachedTokens = tokens;
                }
            }
            finally
            {
                listenerCancellation.Cancel();
                listener.Stop();
                if (callbackTask != null)
                {
                    try { await callbackTask; }
                    catch (OperationCanceledException) { }
                    catch (ObjectDisposedException) { }
                    catch (SocketException) { }
                }
            }
        }

        private static async Task CompleteLoopbackAsync(TcpListener listener, Uri redirectUri, CancellationToken cancellationToken)
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                bool handled = false;
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    var line = new StringBuilder();
                    char[] buffer = new char[1];
                    while (line.Length < 8192 && await reader.ReadAsync(buffer, requestTimeout.Token) == 1 && buffer[0] != '\n')
                    {
                        line.Append(buffer[0]);
                    }

                    string[] parts = line.ToString().TrimEnd('\r').Split(' ');
                    if (line.Length < 8192 && parts.Length == 3 && parts[0] == "GET" &&
                        parts[1].StartsWith(redirectUri.AbsolutePath + "?", StringComparison.Ordinal) &&
                        Uri.TryCreate(redirectUri, parts[1], out var responseUri) &&
                        responseUri.Host == redirectUri.Host && responseUri.Port == redirectUri.Port &&
                        responseUri.AbsolutePath == redirectUri.AbsolutePath)
                    {
                        handled = OAuth2Manager.CompleteAuthRequest(responseUri);
                    }

                    string body = handled ? "Authorization completed. You may close this window." : "Invalid authorization response.";
                    byte[] content = Encoding.UTF8.GetBytes(body);
                    byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {(handled ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, requestTimeout.Token);
                    await stream.WriteAsync(content, requestTimeout.Token);
                    if (handled) return;
                }
                catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    if (handled) return;
                }
            }
        }
    }
}
