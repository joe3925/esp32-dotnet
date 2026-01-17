using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Veldrid;
using Veldrid.Sdl2;
using Veldrid.StartupUtilities;
using ImGuiNET;

class Program
{
    private const string FirebaseDbBaseUrl = "https://cecs-project-b8bfe-default-rtdb.firebaseio.com/";
    private const string FirebaseWebApiKey = "AIzaSyBnT5yr_Y9mFJt44vo41v98g5XlWE5bhjk";

    private static readonly HttpClient _http = new HttpClient();

    // UI state
    private static string _email = "";
    private static string _password = "";
    private static bool _showPassword = false;

    private static string _status = "Not signed in.";
    private static bool _isBusy = false;

    // Auth state
    private static string? _idToken = null;
    private static string? _refreshToken = null;
    private static DateTimeOffset _tokenExpiryUtc = DateTimeOffset.MinValue;
    private static string? _userKey = null; // localId namespace key

    // Data state
    private static List<string> _uuids = new List<string>();
    private static string _newUuid = "";
    private static int _selectedIndex = -1;

    static void Main()
    {
        var windowCI = new WindowCreateInfo(100, 100, 1280, 720, WindowState.Normal, "ESP32 Interface");
        Sdl2Window window = VeldridStartup.CreateWindow(ref windowCI);

        var options = new GraphicsDeviceOptions(
            debug: false,
            swapchainDepthFormat: null,
            syncToVerticalBlank: true,
            resourceBindingModel: ResourceBindingModel.Improved,
            preferStandardClipSpaceYDirection: true,
            preferDepthRangeZeroToOne: true
        );

        GraphicsDevice gd = VeldridStartup.CreateGraphicsDevice(window, options, GraphicsBackend.Direct3D11);
        CommandList cl = gd.ResourceFactory.CreateCommandList();
        ImGuiRenderer imgui = new ImGuiRenderer(gd, gd.MainSwapchain.Framebuffer.OutputDescription, window.Width, window.Height);

        window.Resized += () =>
        {
            gd.MainSwapchain.Resize((uint)window.Width, (uint)window.Height);
            imgui.WindowResized(window.Width, window.Height);
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        double lastTime = stopwatch.Elapsed.TotalSeconds;

        while (window.Exists)
        {
            var snapshot = window.PumpEvents();
            if (!window.Exists) break;

            double now = stopwatch.Elapsed.TotalSeconds;
            float dt = (float)(now - lastTime);
            lastTime = now;

            imgui.Update(dt, snapshot);
            DrawUi();

            cl.Begin();
            cl.SetFramebuffer(gd.MainSwapchain.Framebuffer);
            cl.ClearColorTarget(0, RgbaFloat.Black);

            imgui.Render(gd, cl);

            cl.End();
            gd.SubmitCommands(cl);
            gd.SwapBuffers(gd.MainSwapchain);
        }

        imgui.Dispose();
        cl.Dispose();
        gd.Dispose();
    }

    private static bool IsSignedIn => !string.IsNullOrEmpty(_idToken) && !string.IsNullOrEmpty(_userKey);

    private static void DrawUi()
    {
        // Fill the whole app window (works on older ImGui.NET)
        var io = ImGui.GetIO();
        var size = io.DisplaySize;

        ImGui.SetNextWindowPos(new System.Numerics.Vector2(0, 0), ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);

        ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoTitleBar |
            ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoCollapse;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(10, 10));

        ImGui.Begin("Firebase Realtime DB", flags);

        // --- Auth section ---
        if (!IsSignedIn)
        {
            ImGui.Text("Auth");
            ImGui.InputText("Email", ref _email, 256);

            ImGui.PushItemWidth(-80);
            ImGui.InputText(
                "Password",
                ref _password,
                256,
                _showPassword ? ImGuiInputTextFlags.None : ImGuiInputTextFlags.Password
            );
            ImGui.PopItemWidth();

            ImGui.SameLine();
            ImGui.Checkbox("👁", ref _showPassword);

            using (DisableIf(_isBusy))
            {
                if (ImGui.Button("Sign In"))
                {
                    RunAsync(async () =>
                    {
                        _status = "Signing in...";

                        var auth = await FirebaseSignInAsync(_email, _password);

                        _idToken = auth.IdToken;
                        _refreshToken = auth.RefreshToken;
                        _tokenExpiryUtc = DateTimeOffset.UtcNow.AddSeconds(auth.ExpiresInSeconds - 30);
                        _userKey = auth.LocalId;

                        _selectedIndex = -1;
                        await RefreshListAsync();

                        _status = "Signed in.";
                    });
                }
            }
        }
        else
        {
            ImGui.Text($"Signed in as: {_email}");

            using (DisableIf(_isBusy))
            {
                if (ImGui.Button("Sign Out"))
                    SignOut();

                ImGui.SameLine();

                if (ImGui.Button("Refresh"))
                    RunAsync(RefreshListAsync);
            }

            ImGui.SameLine();
            ImGui.TextDisabled($"Token exp: {_tokenExpiryUtc:HH:mm:ss} UTC");
        }

        ImGui.Separator();
        ImGui.TextWrapped(_status);
        ImGui.Spacing();

        // --- Layout: list takes space, controls at bottom ---
        float footerHeight = ImGui.GetFrameHeightWithSpacing() * 3.5f;
        var avail = ImGui.GetContentRegionAvail();

        ImGui.BeginChild("uuid_list", new System.Numerics.Vector2(0, Math.Max(0, avail.Y - footerHeight)), true);

        if (!IsSignedIn)
        {
            ImGui.TextDisabled("Sign in to view UUIDs.");
            _selectedIndex = -1;
        }
        else if (_uuids.Count == 0)
        {
            ImGui.TextDisabled("(none loaded)");
            _selectedIndex = -1;
        }
        else
        {
            if (_selectedIndex >= _uuids.Count) _selectedIndex = _uuids.Count - 1;

            for (int i = 0; i < _uuids.Count; i++)
            {
                bool selected = (i == _selectedIndex);
                if (ImGui.Selectable(_uuids[i], selected))
                    _selectedIndex = i;
            }
        }

        ImGui.EndChild();

        ImGui.Separator();

        using (DisableIf(_isBusy || !IsSignedIn))
        {
            bool hasSelection = _selectedIndex >= 0 && _selectedIndex < _uuids.Count;

            ImGui.Text("Add UUID");
            ImGui.SameLine();
            ImGui.PushItemWidth(260);
            ImGui.InputText("##new_uuid", ref _newUuid, 128);
            ImGui.PopItemWidth();

            ImGui.SameLine();
            using (DisableIf(_isBusy || string.IsNullOrWhiteSpace(_newUuid)))
            {
                if (ImGui.Button("Add"))
                {
                    string uuidToAdd = _newUuid.Trim();
                    uuidToAdd  = uuidToAdd.Replace(" ", "");
                    RunAsync(async () =>
                    {
                        await EnsureValidIdTokenAsync();
                        string basePath = UserAuthBasePath();
                        await EnsurePathExistsAsync(basePath);

                        await DbPutAsync($"{basePath}/{uuidToAdd}", new { createdUtc = DateTimeOffset.UtcNow.ToString("o") });

                        _status = $"Added {uuidToAdd}.";
                        _newUuid = "";
                        await RefreshListAsync();
                    });
                }
            }

            ImGui.SameLine();
            using (DisableIf(_isBusy || !hasSelection))
            {
                if (ImGui.Button("Remove Selected"))
                {
                    string uuidToRemove = _uuids[_selectedIndex];
                    RunAsync(async () =>
                    {
                        await EnsureValidIdTokenAsync();
                        string basePath = UserAuthBasePath();
                        await DbDeleteAsync($"{basePath}/{uuidToRemove}");
                        _status = $"Removed {uuidToRemove}.";
                        _selectedIndex = -1;
                        await RefreshListAsync();
                    });
                }
            }
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }
    private static void SignOut()
    {
        _idToken = null;
        _refreshToken = null;
        _tokenExpiryUtc = DateTimeOffset.MinValue;
        _userKey = null;

        _uuids.Clear();
        _selectedIndex = -1;
        _newUuid = "";

        _password = "";
        _showPassword = false;

        _status = "Signed out.";
    }

    // ---------------- Firebase REST helpers ----------------

    private static async Task RefreshListAsync()
    {
        await EnsureValidIdTokenAsync();

        string basePath = UserAuthBasePath();
        _status = $"Ensuring {basePath} exists...";
        await EnsurePathExistsAsync(basePath);

        _status = $"Loading {basePath}...";
        _uuids = await DbListChildKeysAsync(basePath);

        _status = $"Loaded {_uuids.Count} UUID(s).";
    }

    private static async Task EnsureValidIdTokenAsync()
    {
        if (string.IsNullOrEmpty(_idToken))
            throw new InvalidOperationException("Not signed in.");

        if (DateTimeOffset.UtcNow < _tokenExpiryUtc)
            return;

        if (string.IsNullOrEmpty(_refreshToken))
            throw new InvalidOperationException("Missing refresh token.");

        _status = "Refreshing token...";
        var refreshed = await FirebaseRefreshTokenAsync(_refreshToken);
        _idToken = refreshed.IdToken;
        _refreshToken = refreshed.RefreshToken ?? _refreshToken;
        _tokenExpiryUtc = DateTimeOffset.UtcNow.AddSeconds(refreshed.ExpiresInSeconds - 30);
        _status = "Token refreshed.";
    }

    private static async Task<AuthResult> FirebaseSignInAsync(string email, string password)
    {
        if (string.IsNullOrWhiteSpace(FirebaseWebApiKey))
            throw new InvalidOperationException("FirebaseWebApiKey is not set.");

        var url = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={FirebaseWebApiKey}";
        var payload = new { email, password, returnSecureToken = true };

        using var resp = await _http.PostAsync(url, JsonContent(payload));
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Sign-in failed: {body}");

        using var doc = JsonDocument.Parse(body);
        string idToken = doc.RootElement.GetProperty("idToken").GetString()!;
        string refreshToken = doc.RootElement.GetProperty("refreshToken").GetString()!;
        int expiresIn = int.Parse(doc.RootElement.GetProperty("expiresIn").GetString()!);
        string localId = doc.RootElement.GetProperty("localId").GetString()!;

        return new AuthResult(idToken, refreshToken, expiresIn, localId);
    }

    private static async Task<RefreshResult> FirebaseRefreshTokenAsync(string refreshToken)
    {
        var url = $"https://securetoken.googleapis.com/v1/token?key={FirebaseWebApiKey}";
        var form = new Dictionary<string, string>
        {
            { "grant_type", "refresh_token" },
            { "refresh_token", refreshToken }
        };

        using var resp = await _http.PostAsync(url, new FormUrlEncodedContent(form));
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Token refresh failed: {body}");

        using var doc = JsonDocument.Parse(body);
        string idToken = doc.RootElement.GetProperty("id_token").GetString()!;
        string? newRefresh = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        int expiresIn = int.Parse(doc.RootElement.GetProperty("expires_in").GetString()!);

        return new RefreshResult(idToken, newRefresh, expiresIn);
    }

    private static async Task<List<string>> DbListChildKeysAsync(string path)
    {
        string url = $"{FirebaseDbBaseUrl.TrimEnd('/')}{NormalizePath(path)}.json?auth={Uri.EscapeDataString(_idToken!)}";

        using var resp = await _http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"DB read failed: {body}");

        if (string.IsNullOrWhiteSpace(body) || body == "null")
            return new List<string>();

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new List<string>();

        var keys = new List<string>();
        foreach (var prop in doc.RootElement.EnumerateObject())
            keys.Add(prop.Name);

        keys.Sort(StringComparer.OrdinalIgnoreCase);
        return keys;
    }

    private static async Task DbPutAsync(string path, object value)
    {
        string url = $"{FirebaseDbBaseUrl.TrimEnd('/')}{NormalizePath(path)}.json?auth={Uri.EscapeDataString(_idToken!)}";
        using var resp = await _http.PutAsync(url, JsonContent(value));
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"DB write failed: {body}");
    }

    private static async Task DbDeleteAsync(string path)
    {
        string url = $"{FirebaseDbBaseUrl.TrimEnd('/')}{NormalizePath(path)}.json?auth={Uri.EscapeDataString(_idToken!)}";
        using var resp = await _http.DeleteAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"DB delete failed: {body}");
    }

    private static string NormalizePath(string path)
    {
        if (!path.StartsWith("/")) path = "/" + path;
        return path;
    }

    private static StringContent JsonContent(object o)
    {
        var json = JsonSerializer.Serialize(o);
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private static string UserAuthBasePath()
    {
        if (string.IsNullOrWhiteSpace(_userKey))
            throw new InvalidOperationException("User key not set (sign in first).");

        return $"/{_userKey}/auth";
    }

    private static async Task EnsurePathExistsAsync(string path)
    {
        var existing = await DbGetRawAsync(path);
        if (existing == "null")
            await DbPutAsync(path, new { });
    }

    private static async Task<string> DbGetRawAsync(string path)
    {
        string url = $"{FirebaseDbBaseUrl.TrimEnd('/')}{NormalizePath(path)}.json?auth={Uri.EscapeDataString(_idToken!)}";

        using var resp = await _http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"DB read failed: {body}");

        return string.IsNullOrWhiteSpace(body) ? "null" : body;
    }

    // ---------------- async runner + UI helpers ----------------

    private static void RunAsync(Func<Task> work)
    {
        if (_isBusy) return;

        _isBusy = true;
        Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                _status = ex.Message;
            }
            finally
            {
                _isBusy = false;
            }
        });
    }

    private static IDisposable DisableIf(bool disabled)
    {
        if (!disabled)
            return new DummyScope();

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * 0.5f);
        return new DisabledScope();
    }

    private struct DisabledScope : IDisposable
    {
        public void Dispose() => ImGui.PopStyleVar();
    }

    private struct DummyScope : IDisposable
    {
        public void Dispose() { }
    }

    // DTOs
    private readonly record struct AuthResult(string IdToken, string RefreshToken, int ExpiresInSeconds, string LocalId);
    private readonly record struct RefreshResult(string IdToken, string? RefreshToken, int ExpiresInSeconds);
}
