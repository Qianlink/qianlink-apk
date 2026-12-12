using System.Net.Http.Headers;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
builder.Services.AddSingleton<DeskStore>();

var app = builder.Build();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();
byte[] MakeSolidPng(int w, int h)
{
    using var ms = new MemoryStream();
    ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
    void Chunk(string type, byte[] data)
    {
        var len = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(data.Length));
        var tb = System.Text.Encoding.ASCII.GetBytes(type);
        ms.Write(len); ms.Write(tb); ms.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var b in tb.Concat(data)) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1; }
        ms.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder((int)~crc)));
    }
    var ihdr = new byte[13];
    BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(w)).CopyTo(ihdr, 0);
    BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(h)).CopyTo(ihdr, 4);
    ihdr[8] = 8; ihdr[9] = 2;
    Chunk("IHDR", ihdr);
    using var raw = new MemoryStream();
    for (int y = 0; y < h; y++) { raw.WriteByte(0); for (int x = 0; x < w; x++) { raw.WriteByte(16); raw.WriteByte(185); raw.WriteByte(129); } }
    using var zms = new MemoryStream();
    using (var zl = new System.IO.Compression.ZLibStream(zms, System.IO.Compression.CompressionLevel.Fastest, true)) raw.WriteTo(zl);
    Chunk("IDAT", zms.ToArray());
    Chunk("IEND", Array.Empty<byte>());
    return ms.ToArray();
}
app.MapGet("/icon-192.png", () => Results.Bytes(MakeSolidPng(192, 192), "image/png"));
app.MapGet("/icon-512.png", () => Results.Bytes(MakeSolidPng(512, 512), "image/png"));

app.MapGet("/api/state", (DeskStore s) => Results.Ok(s.GetPublicState()));

app.MapPost("/api/client/register", (DeskStore s, ClientAuthReq req) =>
{
    var res = s.RegisterClient(req.Uid, req.Password);
    return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
});

app.MapPost("/api/client/login", (DeskStore s, ClientAuthReq req) =>
{
    var res = s.LoginClient(req.Uid, req.Password);
    return res.Ok ? Results.Ok(res) : Results.Unauthorized();
});

app.MapGet("/api/client/history/{uid}", (DeskStore s, string uid) =>
    Results.Ok(new { ok = true, orders = s.GetClientOrders(uid) }));

app.MapGet("/api/track/{token}", (DeskStore s, string token) =>
{
    var ord = s.GetOrderByToken(token.Trim().ToUpper());
    if (ord == null) return Results.NotFound(new { ok = false });
    var elapsedSec = (int)(DateTime.UtcNow - ord.CreatedUtc).TotalSeconds;
    var remSec = Math.Max(0, 3600 - elapsedSec);
    return Results.Ok(new
    {
        ok = true,
        token = ord.Token,
        uid = ord.ClientUid,
        fund = ord.Fund,
        usdt = ord.Usdt,
        inr = ord.Inr,
        status = ord.Status,
        payoutSlipUrl = ord.PayoutSlipUrl,
        remSeconds = remSec
    });
});

app.MapPost("/api/admin/login", (DeskStore s, PassReq req) =>
    s.CheckPassword(req.Password) ? Results.Ok(new { ok = true }) : Results.Unauthorized());

app.MapPost("/api/admin/password", (DeskStore s, ChangePassReq req) =>
{
    if (!s.CheckPassword(req.OldPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
        return Results.BadRequest(new { ok = false });
    s.UpdatePassword(req.NewPassword.Trim());
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/admin/toggle-desk", (DeskStore s, ToggleReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.SetDeskOpen(req.IsOpen);
    return Results.Ok(new { ok = true, isOpen = s.IsDeskOpen });
});

app.MapPost("/api/admin/state", (DeskStore s, PassReq req) =>
    s.CheckPassword(req.Password) ? Results.Ok(s.GetAdminState()) : Results.Unauthorized());

app.MapPost("/api/rates", (DeskStore s, RatesUpdateReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.UpdateRatesAndMins(req.Rates, req.MinLimits);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/settings", (DeskStore s, SettingsUpdateReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.UpdateSettings(req.Settings);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/upload-qr", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    if (!s.CheckPassword(form["password"].ToString())) return Results.Unauthorized();
    var file = form.Files.GetFile("qr");
    if (file == null || file.Length == 0) return Results.BadRequest();
    var www = Path.Combine(env.ContentRootPath, "wwwroot");
    Directory.CreateDirectory(www);
    var ext = Path.GetExtension(file.FileName).ToLower();
    if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".webp") ext = ".jpg";
    var fname = "custom-qr" + ext;
    using var fs = new FileStream(Path.Combine(www, fname), FileMode.Create);
    await file.CopyToAsync(fs);
    s.SetQrUrl("/" + fname);
    return Results.Ok(new { ok = true, url = "/" + fname });
});

app.MapPost("/api/order", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!s.IsDeskOpen) return Results.BadRequest(new { ok = false, msg = "Desk is currently closed!" });
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    var uid = form["uid"].ToString().Trim().ToUpper();
    var fund = form["fund"].ToString().ToLower();
    decimal.TryParse(form["usdt"].ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var usdt);
    var holder = form["holder"].ToString().Trim();
    var accNo = form["accNo"].ToString().Trim();
    var ifsc = form["ifsc"].ToString().Trim().ToUpper();
    var receipt = form.Files.GetFile("receipt");

    if (string.IsNullOrWhiteSpace(uid) || receipt == null || receipt.Length == 0 || !s.ValidateOrder(fund, usdt, holder, accNo, ifsc))
        return Results.BadRequest(new { ok = false, msg = "Invalid order, missing Client UID, or minimum USDT not met." });

    var recDir = Path.Combine(env.ContentRootPath, "wwwroot", "receipts");
    Directory.CreateDirectory(recDir);
    var token = "QL-" + Random.Shared.Next(100000, 999999);
    var ext = Path.GetExtension(receipt.FileName);
    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
    var fileName = $"{token}{ext}";
    var fullPath = Path.Combine(recDir, fileName);

    using (var fs = new FileStream(fullPath, FileMode.Create))
        await receipt.CopyToAsync(fs);

    var ord = s.AddOrder(token, uid, fund, usdt, holder, accNo, ifsc, $"/receipts/{fileName}", fullPath);
    await s.NotifyTelegramWithReceipt(ord, fullPath);
    return Results.Ok(new { ok = true, token = ord.Token, inr = ord.Inr });
});

app.MapPost("/api/mark-paid-with-slip", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    if (!s.CheckPassword(form["password"].ToString())) return Results.Unauthorized();
    var token = form["token"].ToString().Trim().ToUpper();
    var slip = form.Files.GetFile("slip");
    if (slip == null || slip.Length == 0)
        return Results.BadRequest(new { ok = false, msg = "INR payment slip screenshot is mandatory!" });

    var recDir = Path.Combine(env.ContentRootPath, "wwwroot", "receipts");
    Directory.CreateDirectory(recDir);
    var ext = Path.GetExtension(slip.FileName);
    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
    var fileName = $"{token}-INR-PAID{ext}";
    var fullPath = Path.Combine(recDir, fileName);

    using (var fs = new FileStream(fullPath, FileMode.Create))
        await slip.CopyToAsync(fs);

    s.MarkPaidWithSlip(token, $"/receipts/{fileName}", fullPath);
    return Results.Ok(new { ok = true });
});

var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
app.MapGet("/api/apk-db", (IWebHostEnvironment env) =>
{
    var file = Path.Combine(env.ContentRootPath, "apk-db.json");
    if (!File.Exists(file)) return Results.Ok(new { empty = true });
    return Results.Content(File.ReadAllText(file), "application/json");
});

app.MapPost("/api/apk-db", async (HttpRequest req, IWebHostEnvironment env) =>
{
    using var reader = new StreamReader(req.Body);
    var json = await reader.ReadToEndAsync();
    var file = Path.Combine(env.ContentRootPath, "apk-db.json");
    await File.WriteAllTextAsync(file, json);
    return Results.Ok(new { ok = true });
});
app.MapGet("/api/cowpayent-db", (IWebHostEnvironment env) =>
{
    var file = Path.Combine(env.ContentRootPath, "cowpayent-db.json");
    if (!File.Exists(file)) return Results.Ok(new { empty = true });
    return Results.Content(File.ReadAllText(file), "application/json");
});

app.MapPost("/api/cowpayent-db", async (HttpRequest req, IWebHostEnvironment env) =>
{
    using var reader = new StreamReader(req.Body);
    var json = await reader.ReadToEndAsync();
    var file = Path.Combine(env.ContentRootPath, "cowpayent-db.json");
    await File.WriteAllTextAsync(file, json);
    return Results.Ok(new { ok = true });
});


app.Run($"http://0.0.0:{port}");
public record PassReq(string Password);
public record ChangePassReq(string OldPassword, string NewPassword);
public record ToggleReq(string Password, bool IsOpen);
public record ClientAuthReq(string Uid, string Password);
public record RatesUpdateReq(string Password, Dictionary<string, decimal> Rates, Dictionary<string, decimal> MinLimits);
public record SettingsUpdateReq(string Password, AppSettings Settings);

public class AppSettings
{
    public string Wallet { get; set; } = "TBMdnk1sTcAxSjb9b129cvkRs6eb9TQzgt";
    public string EnquiryLink { get; set; } = "https://t.me";
}

public class ClientAccount
{
    public string Uid { get; set; } = "";
    public string Password { get; set; } = "";
    public string CreatedIst { get; set; } = "";
}

public class OrderItem
{
    public string Token { get; set; } = "";
    public string ClientUid { get; set; } = "";
    public string Fund { get; set; } = "";
    public decimal Usdt { get; set; }
    public decimal Rate { get; set; }
    public decimal Inr { get; set; }
    public string Holder { get; set; } = "";
    public string AccNo { get; set; } = "";
    public string Ifsc { get; set; } = "";
    public string ReceiptUrl { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string PayoutSlipUrl { get; set; } = "";
    public string PayoutFilePath { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public DateTime CreatedUtc { get; set; }
    public string TimeIst { get; set; } = "";
}

public class DeskStore
{
    public string BotToken => "8665798621:AAHLX1zR92f2G5b0L_p1hG3_yI_o1H1kK-c";
    public string AdminChatId => "8956956503";

    private readonly object _lock = new();
    private readonly string _dbFile = "qianlink_apk_db.json";
    private string _adminPass = "SAMAR@0219";
    public bool IsDeskOpen { get; private set; } = true;
    public string QrUrl { get; private set; } = "";
    private Dictionary<string, decimal> _rates = new() { ["gaming"] = 104m, ["stock"] = 117m, ["mix"] = 128m, ["pure"] = 145m };
    private Dictionary<string, decimal> _mins = new() { ["gaming"] = 1000m, ["stock"] = 1500m, ["mix"] = 2000m, ["pure"] = 2500m };
    public AppSettings Settings { get; private set; } = new();
    private List<ClientAccount> _clients = new();
    private List<OrderItem> _orders = new();

    public DeskStore() { LoadDb(); }

    private void SaveDb()
    {
        try
        {
            var snap = new { adminPass = _adminPass, isOpen = IsDeskOpen, qrUrl = QrUrl, rates = _rates, mins = _mins, settings = Settings, clients = _clients, orders = _orders };
            File.WriteAllText(_dbFile, JsonSerializer.Serialize(snap));
        }
        catch { }
    }

    private void LoadDb()
    {
        try
        {
            if (!File.Exists(_dbFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_dbFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("adminPass", out var ap)) _adminPass = ap.GetString() ?? _adminPass;
            if (root.TryGetProperty("isOpen", out var io)) IsDeskOpen = io.GetBoolean();
            if (root.TryGetProperty("qrUrl", out var qr)) QrUrl = qr.GetString() ?? "";
            if (root.TryGetProperty("rates", out var rt)) _rates = JsonSerializer.Deserialize<Dictionary<string, decimal>>(rt.GetRawText()) ?? _rates;
            if (root.TryGetProperty("mins", out var mn)) _mins = JsonSerializer.Deserialize<Dictionary<string, decimal>>(mn.GetRawText()) ?? _mins;
            if (root.TryGetProperty("settings", out var st)) Settings = JsonSerializer.Deserialize<AppSettings>(st.GetRawText()) ?? Settings;
            if (root.TryGetProperty("clients", out var cl)) _clients = JsonSerializer.Deserialize<List<ClientAccount>>(cl.GetRawText()) ?? _clients;
            if (root.TryGetProperty("orders", out var or)) _orders = JsonSerializer.Deserialize<List<OrderItem>>(or.GetRawText()) ?? _orders;
        }
        catch { }
    }
    public dynamic RegisterClient(string rawUid, string rawPwd)
    {
        var uid = (rawUid ?? "").Trim().ToUpper();
        var pwd = (rawPwd ?? "").Trim();
        if (uid.Length < 3 || pwd.Length < 4)
            return new { Ok = false, msg = "UID must be at least 3 chars & Password at least 4 chars." };
        lock (_lock)
        {
            if (_clients.Any(c => c.Uid == uid))
                return new { Ok = false, msg = "This UID is already taken! Choose another or Login." };
            _clients.Add(new ClientAccount { Uid = uid, Password = pwd, CreatedIst = DateTime.UtcNow.AddHours(5.5).ToString("dd MMM yyyy, hh:mm tt") });
            SaveDb();
            return new { Ok = true, uid };
        }
    }

    public dynamic LoginClient(string rawUid, string rawPwd)
    {
        var uid = (rawUid ?? "").Trim().ToUpper();
        var pwd = (rawPwd ?? "").Trim();
        lock (_lock)
        {
            var found = _clients.FirstOrDefault(c => c.Uid == uid && c.Password == pwd);
            return found != null ? new { Ok = true, uid = found.Uid } : new { Ok = false, msg = "Invalid UID or Password!" };
        }
    }

    public List<OrderItem> GetClientOrders(string uid)
    {
        var clean = (uid ?? "").Trim().ToUpper();
        lock (_lock) return _orders.Where(o => o.ClientUid == clean).ToList();
    }

    public bool CheckPassword(string p) { lock (_lock) return p == _adminPass; }
    public void UpdatePassword(string np) { lock (_lock) { _adminPass = np; SaveDb(); } }
    public void SetDeskOpen(bool open) { lock (_lock) { IsDeskOpen = open; SaveDb(); } }
    public void SetQrUrl(string u) { lock (_lock) { QrUrl = u; SaveDb(); } }

    public object GetPublicState()
    {
        lock (_lock) return new { isOpen = IsDeskOpen, rates = _rates, minLimits = _mins, settings = Settings, qrUrl = QrUrl };
    }

    public object GetAdminState()
    {
        lock (_lock) return new { isOpen = IsDeskOpen, rates = _rates, minLimits = _mins, settings = Settings, orders = _orders, clients = _clients, qrUrl = QrUrl };
    }

    public void UpdateRatesAndMins(Dictionary<string, decimal> r, Dictionary<string, decimal> m)
    {
        lock (_lock)
        {
            foreach (var kv in r) if (_rates.ContainsKey(kv.Key)) _rates[kv.Key] = kv.Value;
            foreach (var kv in m) if (_mins.ContainsKey(kv.Key)) _mins[kv.Key] = kv.Value;
            SaveDb();
        }
    }

    public void UpdateSettings(AppSettings cfg) { lock (_lock) { Settings = cfg; SaveDb(); } }

    public bool ValidateOrder(string fund, decimal usdt, string holder, string accNo, string ifsc)
    {
        lock (_lock)
        {
            if (!_rates.ContainsKey(fund) || !_mins.ContainsKey(fund)) return false;
            if (usdt < _mins[fund]) return false;
            return !string.IsNullOrWhiteSpace(holder) && !string.IsNullOrWhiteSpace(accNo) && !string.IsNullOrWhiteSpace(ifsc);
        }
    }

    public OrderItem AddOrder(string token, string uid, string fund, decimal usdt, string holder, string accNo, string ifsc, string recUrl, string filePath)
    {
        lock (_lock)
        {
            var rate = _rates[fund];
            var now = DateTime.UtcNow;
            var displayFund = fund == "pure" ? "RED" : fund.ToUpper();
            var item = new OrderItem
            {
                Token = token,
                ClientUid = uid,
                Fund = displayFund,
                Usdt = usdt,
                Rate = rate,
                Inr = Math.Round(usdt * rate, 2),
                Holder = holder,
                AccNo = accNo,
                Ifsc = ifsc,
                ReceiptUrl = recUrl,
                FilePath = filePath,
                Status = "Pending",
                CreatedUtc = now,
                TimeIst = now.AddHours(5.5).ToString("dd MMM yyyy, hh:mm tt")
            };
            _orders.Insert(0, item);
            SaveDb();
            return item;
        }
    }

    public void MarkPaidWithSlip(string token, string slipUrl, string slipPath)
    {
        lock (_lock)
        {
            var x = _orders.FirstOrDefault(i => i.Token == token);
            if (x != null)
            {
                x.Status = "Paid";
                x.PayoutSlipUrl = slipUrl;
                x.PayoutFilePath = slipPath;
                SaveDb();
            }
        }
    }

    public OrderItem? GetOrderByToken(string token)
    {
        lock (_lock) return _orders.FirstOrDefault(i => i.Token == token);
    }

    public async Task NotifyTelegramWithReceipt(OrderItem o, string filePath)
    {
        try
        {
            using var c = new HttpClient();
            string apiBase = "https://" + "api.telegram.org" + "/bot" + BotToken;
            string msg = $"🔔 <b>NEW APK ORDER ({o.Token})</b>\n" +
                         $"👤 Client UID: <code>{o.ClientUid}</code>\n\n" +
                         $"📂 Fund: <b>{o.Fund} FUNDS</b>\n" +
                         $"💵 USDT: <b>{o.Usdt} USDT</b> @ ₹{o.Rate}\n" +
                         $"💰 Total INR: <b>₹{o.Inr:N2}</b>\n\n" +
                         $"🏦 <b>Bank Payout Details:</b>\n" +
                         $"• Name: <code>{o.Holder}</code>\n" +
                         $"• A/C No: <code>{o.AccNo}</code>\n" +
                         $"• IFSC: <code>{o.Ifsc}</code>\n\n" +
                         $"🕒 Time: {o.TimeIst}";

            await c.PostAsync(apiBase + "/sendMessage", new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", AdminChatId),
                new KeyValuePair<string, string>("text", msg),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            }));

            using var mp = new MultipartFormDataContent();
            mp.Add(new StringContent(AdminChatId), "chat_id");
            mp.Add(new StringContent($"🧾 Receipt ({o.Token} | UID: {o.ClientUid})"), "caption");
            var fileBytes = await File.ReadAllBytesAsync(filePath);
            var fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
            mp.Add(fileContent, "document", Path.GetFileName(filePath));

            await c.PostAsync(apiBase + "/sendDocument", mp);
        }
        catch { }
    }
}
public static class PngGen
{
    public static byte[] MakeSolidPng(int w, int h, byte r, byte g, byte b)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        WriteChunk(ms, "IHDR", BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(w))
            .Concat(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(h)))
            .Concat(new byte[] { 8, 2, 0, 0, 0 }).ToArray());
        int rowLen = 1 + w * 3;
        byte[] raw = new byte[rowLen * h];
        for (int y = 0; y < h; y++)
        {
            int off = y * rowLen;
            raw[off] = 0;
            for (int x = 0; x < w; x++) { raw[off + 1 + x * 3] = r; raw[off + 2 + x * 3] = g; raw[off + 3 + x * 3] = b; }
        }
        using var zms = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(zms, System.IO.Compression.CompressionLevel.Fastest, true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT", zms.ToArray());
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }
    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        s.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(data.Length)));
        byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t); s.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (byte bt in t.Concat(data)) { crc ^= bt; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1; }
        s.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder((int)(crc ^ 0xFFFFFFFF))));
    }
}

