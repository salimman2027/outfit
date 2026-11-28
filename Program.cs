// دولابي الذكي — سيرفر ASP.NET Core (.NET 8) على SQL Server
// نفس الـ API بتاع نسخة Node بالظبط، فالواجهة (wwwroot) وتطبيق الأندرويد مش محتاجين أي تغيير.
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Mail;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = 20 * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 20 * 1024 * 1024);
// مفاتيح الـ AI بتتخزن مشفّرة في الداتا بيز؛ مفتاح التشفير نفسه في App_Data/keys (مش بيتمسح مع الـ deploy)
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys")))
    .SetApplicationName("dolaby");
var app = builder.Build();

var cfg = app.Configuration;
Settings.Prot = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("dolaby.ai-keys");
App.ConnStr = cfg.GetConnectionString("Default") ?? "";
if (string.IsNullOrWhiteSpace(App.ConnStr))
{
    // الإعدادات من web.config: DB_SERVER / DB_NAME / DB_USER / DB_PASSWORD
    var pw = cfg["DB_PASSWORD"] ?? "";
    if (pw == "" || pw.StartsWith("PUT-"))
        App.SetupError = "باسورد الداتا بيز مش متحط. افتح web.config على الاستضافة وحطه مكان PUT-DB-PASSWORD.";
    else App.ConnStr = new SqlConnectionStringBuilder
    {
        DataSource = cfg["DB_SERVER"] ?? "", InitialCatalog = cfg["DB_NAME"] ?? "", UserID = cfg["DB_USER"] ?? "",
        Password = pw, Encrypt = true, TrustServerCertificate = true,
    }.ConnectionString;
}
App.ApiKey = cfg["Anthropic:ApiKey"] ?? "";
if (string.IsNullOrWhiteSpace(App.ApiKey) || App.ApiKey.StartsWith("PUT-")) App.ApiKey = cfg["ANTHROPIC_API_KEY"] ?? "";
if (App.ApiKey.StartsWith("PUT-")) App.ApiKey = "";
App.Model = cfg["Anthropic:Model"] ?? "claude-sonnet-5-5";
App.PublicUrl = cfg["SITE_URL"] ?? "";
Mailer.Host = cfg["SMTP_HOST"] ?? ""; Mailer.User = cfg["SMTP_USER"] ?? ""; Mailer.Pass = cfg["SMTP_PASS"] ?? "";
Mailer.From = cfg["SMTP_FROM"] ?? Mailer.User;
if (int.TryParse(cfg["SMTP_PORT"], out var sp)) Mailer.Port = sp;
App.Daily = int.TryParse(cfg["DailyAnalyses"], out var dl) ? dl : 40;
App.AllowSignup = cfg["AllowSignup"] != "false";
App.Mock = cfg["MockAi"] == "true";
App.ImagesDir = Path.Combine(app.Environment.ContentRootPath, cfg["ImagesDir"] ?? Path.Combine("App_Data", "images"));
Directory.CreateDirectory(App.ImagesDir);
await App.TrySetup();

// ---------- أخطاء وهيدرز ----------
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (!App.Ready && !await App.TrySetup())
    {
        // الموقع مش جاهز: اعرض السبب بدل ما يقع
        app.Logger.LogError("Setup: {err}", App.SetupError);
        if (ctx.Request.Path.StartsWithSegments("/api")) { await Results.Json(new { error = App.SetupError }, statusCode: 503).ExecuteAsync(ctx); return; }
        ctx.Response.StatusCode = 503; ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync("<!doctype html><html dir=rtl><meta charset=utf-8><meta name=viewport content='width=device-width'><body style='font-family:sans-serif;padding:24px;background:#f1d3a2'><h2>دولابي لسه مش جاهز</h2><p>" +
            System.Net.WebUtility.HtmlEncode(App.SetupError ?? "") + "</p></body></html>");
        return;
    }
    try { await next(); }
    catch (ApiError e) { if (!ctx.Response.HasStarted) await Results.Json(new { error = e.Message }, statusCode: e.Status).ExecuteAsync(ctx); }
    catch (BadHttpRequestException e) { if (!ctx.Response.HasStarted) await Results.Json(new { error = e.StatusCode == 413 ? "الملف كبير قوي." : "بيانات غلط." }, statusCode: e.StatusCode).ExecuteAsync(ctx); }
    catch (Exception e)
    {
        app.Logger.LogError(e, "unhandled");
        if (!ctx.Response.HasStarted) await Results.Json(new { error = "حصلت مشكلة في السيرفر." }, statusCode: 500).ExecuteAsync(ctx);
    }
});

// ---------- الواجهة ----------
var types = new FileExtensionContentTypeProvider();
types.Mappings[".webmanifest"] = "application/manifest+json";
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = types,
    OnPrepareResponse = c =>
    {
        var n = c.File.Name;
        c.Context.Response.Headers["Cache-Control"] = n.EndsWith(".html") || n == "sw.js" ? "no-cache" : "public, max-age=86400";
    }
});

// ---------- الحساب ----------
app.MapPost("/api/register", (HttpContext ctx, AuthReq b) => Auth(ctx, b, true));
app.MapPost("/api/login", (HttpContext ctx, AuthReq b) => Auth(ctx, b, false));

async Task<IResult> Auth(HttpContext ctx, AuthReq b, bool register)
{
    if (App.Limited("auth:" + ctx.Connection.RemoteIpAddress, 20, TimeSpan.FromMinutes(10)))
        return Err(429, "محاولات كتير، استنى شوية.");
    var email = (b.Email ?? "").Trim().ToLowerInvariant();
    var pass = b.Password ?? "";
    if (email.Length > 200 || !Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]+$") || pass.Length < 6 || pass.Length > 200)
        return Err(400, "إيميل صحيح وباسورد 6 حروف على الأقل.");
    await using var c = await Db.Open();
    string? uid = null, stored = null;
    await using (var r = await Db.Cmd(c, "SELECT id, pass FROM dl_users WHERE email=@e", ("@e", email)).ExecuteReaderAsync())
        if (await r.ReadAsync()) { uid = r.GetString(0); stored = r.GetString(1); }
    if (register)
    {
        if (!App.AllowSignup) return Err(403, "التسجيل مقفول.");
        if (uid != null) return Err(409, "الإيميل ده متسجل قبل كده.");
        uid = App.NewId();
        try
        {
            await Db.Cmd(c, "INSERT INTO dl_users(id,email,pass,created) VALUES(@i,@e,@p,SYSUTCDATETIME())",
                ("@i", uid), ("@e", email), ("@p", Pw.Hash(pass))).ExecuteNonQueryAsync();
        }
        catch (SqlException e) when (e.Number is 2627 or 2601) { return Err(409, "الإيميل ده متسجل قبل كده."); }
    }
    else if (uid == null || stored == null || !Pw.Check(pass, stored)) return Err(401, "الإيميل أو الباسورد غلط.");
    var token = App.NewId(32);
    var days = register || b.Remember == true ? 90 : 1;   // «تذكرني»: 90 يوم، غير كده يوم واحد
    await Db.Cmd(c, "INSERT INTO dl_sessions(token,user_id,created,expires) VALUES(@t,@u,SYSUTCDATETIME(),DATEADD(day,@d,SYSUTCDATETIME()))",
        ("@t", token), ("@u", uid), ("@d", days)).ExecuteNonQueryAsync();
    return Results.Json(new { token, email });
}

app.MapPost("/api/logout", async (HttpContext ctx) =>
{
    var t = App.TokenOf(ctx);
    if (t != null) { await using var c = await Db.Open(); await Db.Cmd(c, "DELETE FROM dl_sessions WHERE token=@t", ("@t", t)).ExecuteNonQueryAsync(); }
    return Results.Json(new { ok = true });
});

app.MapPost("/api/forgot", async (HttpContext ctx, ForgotReq b) =>
{
    if (App.Limited("forgot:" + ctx.Connection.RemoteIpAddress, 5, TimeSpan.FromMinutes(15)))
        return Err(429, "محاولات كتير، استنى شوية.");
    if (!Mailer.Enabled) return Err(503, "استرجاع كلمة المرور مش متفعّل على السيرفر لسه (إعدادات SMTP ناقصة في web.config).");
    var email = (b.Email ?? "").Trim().ToLowerInvariant();
    await using var c = await Db.Open();
    var uid = Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]+$")
        ? await Db.Cmd(c, "SELECT id FROM dl_users WHERE email=@e", ("@e", email)).ExecuteScalarAsync() as string : null;
    if (uid != null)   // نفس الرد في الحالتين عشان محدش يعرف مين متسجل
    {
        var token = App.NewId(32);
        await Db.Cmd(c, @"DELETE FROM dl_resets WHERE user_id=@u OR expires < SYSUTCDATETIME();
INSERT INTO dl_resets(token_hash,user_id,expires) VALUES(@h,@u,DATEADD(hour,1,SYSUTCDATETIME()));",
            ("@u", uid), ("@h", App.Sha(token))).ExecuteNonQueryAsync();
        var link = $"{App.SiteUrl(ctx)}/?reset={token}";
        try
        {
            await Mailer.Send(email, "دولابي: تغيير كلمة المرور",
                $"<div dir=rtl style='font-family:sans-serif'><h2>تغيير كلمة المرور</h2><p>دوس على الزرار ده عشان تعمل باسورد جديد. اللينك شغال لمدة ساعة.</p>" +
                $"<p><a href='{link}' style='background:#151515;color:#fff;padding:12px 22px;border-radius:30px;text-decoration:none'>غيّر الباسورد</a></p>" +
                "<p style='color:#777'>لو إنت ماطلبتش ده، تجاهل الرسالة.</p></div>");
        }
        catch (Exception e) { app.Logger.LogError(e, "SMTP"); return Err(502, "ماعرفتش أبعت الإيميل دلوقتي، جرّب كمان شوية."); }
    }
    return Results.Json(new { ok = true });
});

app.MapPost("/api/reset", async (HttpContext ctx, ResetReq b) =>
{
    if (App.Limited("reset:" + ctx.Connection.RemoteIpAddress, 10, TimeSpan.FromMinutes(15))) return Err(429, "محاولات كتير، استنى شوية.");
    var pass = b.Password ?? "";
    if (b.Token == null || !Regex.IsMatch(b.Token, "^[0-9a-f]{64}$")) return Err(400, "اللينك مش صحيح.");
    if (pass.Length < 6 || pass.Length > 200) return Err(400, "الباسورد لازم 6 حروف على الأقل.");
    await using var c = await Db.Open();
    var uid = await Db.Cmd(c, "SELECT user_id FROM dl_resets WHERE token_hash=@h AND expires > SYSUTCDATETIME()", ("@h", App.Sha(b.Token))).ExecuteScalarAsync() as string;
    if (uid == null) return Err(400, "اللينك انتهى أو اتستخدم قبل كده. اطلب لينك جديد.");
    await Db.Cmd(c, @"UPDATE dl_users SET pass=@p WHERE id=@u;
DELETE FROM dl_resets WHERE user_id=@u;
DELETE FROM dl_sessions WHERE user_id=@u;", ("@p", Pw.Hash(pass)), ("@u", uid)).ExecuteNonQueryAsync();
    return Results.Json(new { ok = true });
});

app.MapPut("/api/profile", async (HttpContext ctx, ProfileReq b) =>
{
    var uid = await App.RequireUser(ctx);
    await using var c = await Db.Open();
    async Task<bool> Own(string? x) => x != null && App.IsId(x) &&
        await Db.Cmd(c, "SELECT 1 FROM dl_images WHERE id=@i AND user_id=@u", ("@i", x), ("@u", uid)).ExecuteScalarAsync() != null;
    if (await Own(b.Face)) await Db.Cmd(c, "UPDATE dl_users SET face_image=@x WHERE id=@u", ("@x", b.Face), ("@u", uid)).ExecuteNonQueryAsync();
    if (await Own(b.Body)) await Db.Cmd(c, "UPDATE dl_users SET body_image=@x WHERE id=@u", ("@x", b.Body), ("@u", uid)).ExecuteNonQueryAsync();
    if (b.HomeName != null) await Db.Cmd(c, "UPDATE dl_users SET home_name=@x WHERE id=@u", ("@x", App.Cut(b.HomeName.Trim(), 40)), ("@u", uid)).ExecuteNonQueryAsync();
    if (b.ResName != null) await Db.Cmd(c, "UPDATE dl_users SET res_name=@x WHERE id=@u", ("@x", App.Cut(b.ResName.Trim(), 40)), ("@u", uid)).ExecuteNonQueryAsync();
    if (b.CurLoc is "home" or "res") await Db.Cmd(c, "UPDATE dl_users SET cur_loc=@x WHERE id=@u", ("@x", b.CurLoc), ("@u", uid)).ExecuteNonQueryAsync();
    if (b.Wash != null)
    {
        var old = await Db.Cmd(c, "SELECT wash_json FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteScalarAsync() as string;
        var w = Db.Wash(old);
        foreach (var (k, v) in b.Wash) if (w.ContainsKey(k) && v is >= 0 and <= 7) w[k] = v;
        await Db.Cmd(c, "UPDATE dl_users SET wash_json=@x WHERE id=@u", ("@x", JsonSerializer.Serialize(w)), ("@u", uid)).ExecuteNonQueryAsync();
    }
    if (b.Model != null)
    {
        // صور الموديل: plain / eye / sun / jacket / vest، كل واحدة = صورة + خريطة القطع
        var cur = new Dictionary<string, Dictionary<string, string>>();
        var old = await Db.Cmd(c, "SELECT model_json FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteScalarAsync() as string;
        if (old != null) { try { cur = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(old) ?? new(); } catch { } }
        foreach (var (v, part) in b.Model)
        {
            if (!Regex.IsMatch(v, "^[a-z0-9]{1,16}$")) continue;
            if (part == null) { cur.Remove(v); continue; }
            if (cur.Count >= 16 && !cur.ContainsKey(v)) continue;
            if (part.TryGetValue("base", out var bs) && part.TryGetValue("label", out var lb) && await Own(bs) && await Own(lb))
            {
                var g = part.TryGetValue("glasses", out var gv) && gv is "eye" or "sun" ? gv : "none";
                var ly = part.TryGetValue("layer", out var lv) && lv is "jacket" or "vest" ? lv : "none";
                var sh = part.TryGetValue("shoe", out var sv) && App.IsHex(sv) ? sv : "";
                cur[v] = new() { ["base"] = bs, ["label"] = lb, ["glasses"] = g!, ["layer"] = ly!, ["shoe"] = sh! };
            }
        }
        await Db.Cmd(c, "UPDATE dl_users SET model_json=@x WHERE id=@u", ("@x", JsonSerializer.Serialize(cur)), ("@u", uid)).ExecuteNonQueryAsync();
    }
    return Results.Json(await Db.Profile(c, uid));
});

// ---------- لبسي الجاهز (صور في wwwroot/seed) ----------
app.MapPost("/api/seed", async (HttpContext ctx) =>
{
    var uid = await App.RequireUser(ctx);
    var dir = Path.Combine(app.Environment.WebRootPath, "seed");
    if (!Directory.Exists(dir)) return Err(404, "مفيش صور جاهزة على السيرفر.");
    await using var c = await Db.Open();
    async Task<string> CopyImage(string name)
    {
        var id = App.NewId(); var file = id + ".jpg";
        File.Copy(Path.Combine(dir, name), Path.Combine(App.ImagesDir, file));
        await Db.Cmd(c, "INSERT INTO dl_images(id,user_id,[file],created) VALUES(@i,@u,@f,SYSUTCDATETIME())", ("@i", id), ("@u", uid), ("@f", file)).ExecuteNonQueryAsync();
        return id;
    }
    int added = 0, skipped = 0;
    foreach (var s in Seed.Items)
    {
        // لو عندك قطعة بنفس النوع ونفس الوصف، مانكررهاش
        // القطعة موجودة؟ حدّث صورتها بالصورة الجديدة بدل ما نكررها
        var (oldId, oldImg) = ("", "");
        await using (var r = await Db.Cmd(c, "SELECT TOP 1 id, image FROM dl_items WHERE user_id=@u AND category=@c AND descr=@d", ("@u", uid), ("@c", s.Cat), ("@d", s.Desc)).ExecuteReaderAsync())
            if (await r.ReadAsync()) { oldId = r.GetString(0); oldImg = r.IsDBNull(1) ? "" : r.GetString(1); }
        if (oldId != "")
        {
            var fresh = await CopyImage(s.File);
            await Db.Cmd(c, "UPDATE dl_items SET image=@im WHERE id=@i", ("@im", fresh), ("@i", oldId)).ExecuteNonQueryAsync();
            if (oldImg != "" && await Db.Cmd(c, "SELECT TOP 1 1 FROM dl_items WHERE image=@x OR source=@x", ("@x", oldImg)).ExecuteScalarAsync() == null)
            {
                var f = (string?)await Db.Cmd(c, "SELECT [file] FROM dl_images WHERE id=@x", ("@x", oldImg)).ExecuteScalarAsync();
                if (f != null) { try { File.Delete(Path.Combine(App.ImagesDir, f)); } catch { } }
                await Db.Cmd(c, "DELETE FROM dl_images WHERE id=@x", ("@x", oldImg)).ExecuteNonQueryAsync();
            }
            skipped++; continue;
        }
        var img = await CopyImage(s.File);
        await Db.Cmd(c, "INSERT INTO dl_items(id,user_id,kind,category,color,pattern,descr,image,source,added) VALUES(@i,@u,'item',@c,@co,@p,@d,@im,@s,@a)",
            ("@i", App.NewId()), ("@u", uid), ("@c", s.Cat), ("@co", s.Color), ("@p", s.Pattern), ("@d", s.Desc), ("@im", img), ("@s", null), ("@a", App.Today())).ExecuteNonQueryAsync();
        added++;
    }
    return Results.Json(new { added, refreshed = skipped });
});

// ---------- الدولاب ----------
app.MapGet("/api/state", async (HttpContext ctx) =>
{
    var uid = await App.RequireUser(ctx);
    await using var c = await Db.Open();
    var email = (string?)await Db.Cmd(c, "SELECT email FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteScalarAsync();
    var profile = await Db.Profile(c, uid);
    var items = new List<object>(); var wish = new List<object>();
    await using (var r = await Db.Cmd(c, $"SELECT {Db.ItemCols} FROM dl_items WHERE user_id=@u ORDER BY added, seq", ("@u", uid)).ExecuteReaderAsync())
        while (await r.ReadAsync()) { var it = Db.ReadItem(r); (it.kind == "want" ? wish : items).Add(it); }
    var worn = new Dictionary<string, string[]>();
    await using (var r = await Db.Cmd(c, "SELECT day, ids FROM dl_worn WHERE user_id=@u", ("@u", uid)).ExecuteReaderAsync())
        while (await r.ReadAsync()) worn[r.GetString(0)] = JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? Array.Empty<string>();
    var isAdmin = await App.IsAdmin(uid);
    return Results.Json(new { email, isAdmin, profile, items, wish, worn });
});

app.MapPost("/api/images", async (HttpContext ctx) =>
{
    var uid = await App.RequireUser(ctx);
    var buf = await App.ReadBody(ctx, App.MaxImg);
    var mime = App.ImageMime(buf) ?? throw new ApiError(415, "الملف مش صورة.");
    var id = App.NewId();
    var file = id + (mime == "image/png" ? ".png" : mime == "image/webp" ? ".webp" : ".jpg");
    await File.WriteAllBytesAsync(Path.Combine(App.ImagesDir, file), buf);
    await using var c = await Db.Open();
    await Db.Cmd(c, "INSERT INTO dl_images(id,user_id,[file],created) VALUES(@i,@u,@f,SYSUTCDATETIME())", ("@i", id), ("@u", uid), ("@f", file)).ExecuteNonQueryAsync();
    return Results.Json(new { id });
});

app.MapGet("/img/{id}", async (HttpContext ctx, string id) =>
{
    if (!App.IsId(id)) return Results.NotFound();
    var uid = await App.UserOf(ctx);
    if (uid == null) return Results.NotFound();
    await using var c = await Db.Open();
    var file = (string?)await Db.Cmd(c, "SELECT [file] FROM dl_images WHERE id=@i AND user_id=@u", ("@i", id), ("@u", uid)).ExecuteScalarAsync();
    var path = file == null ? null : Path.Combine(App.ImagesDir, file);
    if (path == null || !File.Exists(path)) return Results.NotFound();
    ctx.Response.Headers["Cache-Control"] = "private, max-age=31536000, immutable";
    var mime = file!.EndsWith(".png") ? "image/png" : file.EndsWith(".webp") ? "image/webp" : "image/jpeg";
    return Results.File(path, mime);
});

app.MapPost("/api/items", async (HttpContext ctx, ItemReq b) =>
{
    var uid = await App.RequireUser(ctx);
    if (!App.Cats.Contains(b.Category ?? "") || (b.Kind != "item" && b.Kind != "want")) return Err(400, "بيانات ناقصة.");
    await using var c = await Db.Open();
    async Task<string?> Own(string? x) => x != null && App.IsId(x) &&
        await Db.Cmd(c, "SELECT 1 FROM dl_images WHERE id=@i AND user_id=@u", ("@i", x), ("@u", uid)).ExecuteScalarAsync() != null ? x : null;
    var loc = b.Loc is "home" or "res" ? b.Loc : null;
    var color = App.IsHex(b.Color) ? b.Color!.ToLowerInvariant() : "#888888";
    var pattern = App.Patterns.Contains(b.Pattern ?? "") ? b.Pattern ?? "" : "";
    if (b.Force != true)
    {
        // منع التكرار: نفس النوع + لون قريب جداً + نفس النقشة + في نفس المكان (البلد الأم أو الإقامة)
        await using var r = await Db.Cmd(c, $"SELECT {Db.ItemCols} FROM dl_items WHERE user_id=@u AND kind=@k AND category=@c", ("@u", uid), ("@k", b.Kind), ("@c", b.Category)).ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var x = Db.ReadItem(r);
            var samePlace = loc == null || x.loc == null || x.loc == loc;
            var samePattern = pattern == "" || x.pattern == "" || x.pattern == pattern;
            if (samePlace && samePattern && Colors.DeltaE(x.color, color) < 14)
                return Results.Json(new { error = $"عندك «{(x.desc != "" ? x.desc : "قطعة")}» شبهها جداً" + (x.loc == null ? "." : x.loc == "home" ? " في البلد الأم." : " في الإقامة."), twin = new { x.id, x.desc, x.image } }, statusCode: 409);
        }
    }
    var it = new ItemOut(App.NewId(), b.Kind!, b.Category!, color, pattern, App.Cut(b.Desc, 80), await Own(b.Image), await Own(b.Source), App.Today(), loc);
    await Db.Cmd(c, "INSERT INTO dl_items(id,user_id,kind,category,color,pattern,descr,image,source,added,loc) VALUES(@i,@u,@k,@c,@co,@p,@d,@im,@s,@a,@l)",
        ("@i", it.id), ("@u", uid), ("@k", it.kind), ("@c", it.category), ("@co", it.color), ("@p", it.pattern), ("@d", it.desc),
        ("@im", it.image), ("@s", it.source), ("@a", it.added), ("@l", it.loc)).ExecuteNonQueryAsync();
    return Results.Json(it);
});

app.MapPatch("/api/items/{id}", async (HttpContext ctx, string id, PatchReq b) =>
{
    var uid = await App.RequireUser(ctx);
    await using var c = await Db.Open();
    if (!App.IsId(id) || await Db.FindItem(c, id, uid) == null) return Err(404, "مش موجودة.");
    if (b.Kind is "item" or "want")
        await Db.Cmd(c, "UPDATE dl_items SET kind=@k, added=@a WHERE id=@i", ("@k", b.Kind), ("@a", App.Today()), ("@i", id)).ExecuteNonQueryAsync();
    if (App.Cats.Contains(b.Category ?? ""))
        await Db.Cmd(c, "UPDATE dl_items SET category=@c WHERE id=@i", ("@c", b.Category), ("@i", id)).ExecuteNonQueryAsync();
    if (b.Loc is "home" or "res" or "")
        await Db.Cmd(c, "UPDATE dl_items SET loc=@l WHERE id=@i", ("@l", b.Loc == "" ? null : b.Loc), ("@i", id)).ExecuteNonQueryAsync();
    return Results.Json(await Db.FindItem(c, id, uid));
});

app.MapDelete("/api/items/{id}", async (HttpContext ctx, string id) =>
{
    var uid = await App.RequireUser(ctx);
    await using var c = await Db.Open();
    var it = App.IsId(id) ? await Db.FindItem(c, id, uid) : null;
    if (it == null) return Err(404, "مش موجودة.");
    await Db.Cmd(c, "DELETE FROM dl_items WHERE id=@i", ("@i", id)).ExecuteNonQueryAsync();
    foreach (var img in new[] { it.image, it.source })   // امسح الصور اللي مابقاش حد بيستخدمها
    {
        if (img == null) continue;
        if (await Db.Cmd(c, "SELECT TOP 1 1 FROM dl_items WHERE image=@x OR source=@x UNION ALL SELECT TOP 1 1 FROM dl_users WHERE face_image=@x OR body_image=@x OR model_json LIKE '%' + @x + '%'", ("@x", img)).ExecuteScalarAsync() != null) continue;
        var file = (string?)await Db.Cmd(c, "SELECT [file] FROM dl_images WHERE id=@x", ("@x", img)).ExecuteScalarAsync();
        if (file != null) { try { File.Delete(Path.Combine(App.ImagesDir, file)); } catch { } }
        await Db.Cmd(c, "DELETE FROM dl_images WHERE id=@x", ("@x", img)).ExecuteNonQueryAsync();
    }
    return Results.Json(new { ok = true });
});

app.MapPut("/api/worn", async (HttpContext ctx, WornReq b) =>
{
    var uid = await App.RequireUser(ctx);
    if (b.Day == null || !Regex.IsMatch(b.Day, @"^\d{4}-\d{2}-\d{2}$") || b.Ids == null) return Err(400, "بيانات غلط.");
    var list = b.Ids.Where(App.IsId).Distinct().Take(8).ToArray();
    var ids = JsonSerializer.Serialize(list);
    await using var c = await Db.Open();
    // اللبسة بتتحسب مرة واحدة في اليوم: اللي اتضاف النهارده +1، واللي اتشال -1
    var before = Array.Empty<string>();
    if (await Db.Cmd(c, "SELECT ids FROM dl_worn WHERE user_id=@u AND day=@d", ("@u", uid), ("@d", b.Day)).ExecuteScalarAsync() is string prev)
        before = JsonSerializer.Deserialize<string[]>(prev) ?? before;
    var wash = Db.Wash(await Db.Cmd(c, "SELECT wash_json FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteScalarAsync() as string);
    var toLaundry = new List<string>();
    foreach (var id in list.Except(before))
    {
        var it = await Db.FindItem(c, id, uid); if (it == null) continue;
        var limit = wash.TryGetValue(it.category, out var l) ? l : 0;
        var dirty = limit > 0 && it.wears + 1 >= limit;
        await Db.Cmd(c, "UPDATE dl_items SET wears=wears+1, dirty=CASE WHEN @dirty=1 THEN 1 ELSE dirty END WHERE id=@i AND user_id=@u",
            ("@dirty", dirty), ("@i", id), ("@u", uid)).ExecuteNonQueryAsync();
        if (dirty && !it.dirty) toLaundry.Add(id);
    }
    foreach (var id in before.Except(list).Where(App.IsId))
        await Db.Cmd(c, "UPDATE dl_items SET wears=CASE WHEN wears>0 THEN wears-1 ELSE 0 END WHERE id=@i AND user_id=@u", ("@i", id), ("@u", uid)).ExecuteNonQueryAsync();
    await Db.Cmd(c, @"UPDATE dl_worn SET ids=@ids WHERE user_id=@u AND day=@d;
IF @@ROWCOUNT=0 INSERT INTO dl_worn(user_id,day,ids) VALUES(@u,@d,@ids);
DELETE FROM dl_worn WHERE user_id=@u AND day<@min;",
        ("@ids", ids), ("@u", uid), ("@d", b.Day), ("@min", DateTime.UtcNow.AddDays(-60).ToString("yyyy-MM-dd"))).ExecuteNonQueryAsync();
    var changed = new List<ItemOut>();
    foreach (var id in list.Union(before).Where(App.IsId)) if (await Db.FindItem(c, id, uid) is ItemOut o) changed.Add(o);
    return Results.Json(new { ok = true, items = changed, toLaundry });
});

// ---------- سلة الغسيل والمغسلة ----------
// action: dirty = في السلة، send = اتبعتت للمغسلة (sent = التاريخ)، back = رجعت السلة، clean/receive = نضيفة والعداد يرجع صفر
app.MapPost("/api/laundry", async (HttpContext ctx, LaundryReq b) =>
{
    var uid = await App.RequireUser(ctx);
    var action = b.Action ?? (b.Dirty == true ? "dirty" : b.Dirty == false ? "clean" : null);
    var sql = action switch
    {
        "dirty" => "UPDATE dl_items SET dirty=1, sent=NULL WHERE id=@i AND user_id=@u",
        "send" => "UPDATE dl_items SET dirty=1, sent=@d WHERE id=@i AND user_id=@u",
        "back" => "UPDATE dl_items SET sent=NULL WHERE id=@i AND user_id=@u",
        "clean" or "receive" => "UPDATE dl_items SET dirty=0, wears=0, sent=NULL WHERE id=@i AND user_id=@u",
        _ => null
    };
    if (b.Ids == null || sql == null) return Err(400, "بيانات غلط.");
    var day = b.Day != null && Regex.IsMatch(b.Day, @"^\d{4}-\d{2}-\d{2}$") ? b.Day : App.Today();
    await using var c = await Db.Open();
    var changed = new List<ItemOut>();
    foreach (var id in b.Ids.Where(App.IsId).Distinct().Take(200))
    {
        await Db.Cmd(c, sql, ("@i", id), ("@u", uid), ("@d", day)).ExecuteNonQueryAsync();
        if (await Db.FindItem(c, id, uid) is ItemOut o) changed.Add(o);
    }
    return Results.Json(new { items = changed });
});

// ---------- الإدارة: إعدادات الذكاء الاصطناعي (أول حساب اتسجل = الأدمن) ----------
app.MapGet("/api/admin/settings", async (HttpContext ctx) =>
{
    await App.RequireAdmin(ctx);
    return Results.Json(Settings.Public());
});

app.MapPut("/api/admin/settings", async (HttpContext ctx, AdminReq b) =>
{
    await App.RequireAdmin(ctx);
    if (b.Provider != null && Settings.Providers.Contains(b.Provider)) await Settings.Save("provider", b.Provider);
    if (b.Models != null)
        foreach (var (p, m) in b.Models)
            if (Settings.Providers.Contains(p) && m != null && Regex.IsMatch(m.Trim(), @"^[A-Za-z0-9._:\-/]{2,80}$")) await Settings.Save("model_" + p, m.Trim());
    if (b.Keys != null)
        foreach (var (p, k) in b.Keys)
            if (Settings.Providers.Contains(p) && k != null)
            {
                var key = k.Trim();
                if (key == "") await Settings.Delete("key_" + p);               // فاضي = امسح المفتاح
                else if (key.Length is >= 10 and <= 300) await Settings.Save("key_" + p, Settings.Prot!.Protect(key));
            }
    if (b.Daily is >= 1 and <= 1000) await Settings.Save("daily", b.Daily.Value.ToString());
    if (b.ImageModel != null && Regex.IsMatch(b.ImageModel.Trim(), @"^[A-Za-z0-9._:\-/]{2,80}$")) await Settings.Save("model_gemini_image", b.ImageModel.Trim());
    if (b.AllowSignup != null) await Settings.Save("allow_signup", b.AllowSignup.Value ? "1" : "0");
    await Settings.Load();
    return Results.Json(Settings.Public());
});

app.MapPost("/api/admin/test", async (HttpContext ctx, TestReq b) =>
{
    await App.RequireAdmin(ctx);
    var p = Settings.Providers.Contains(b.Provider ?? "") ? b.Provider! : Settings.Provider;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var text = await Ai.AskRaw("Reply with exactly this JSON and nothing else: {\"ok\":true}", null, null, 200, p);
    return Results.Json(new { ok = text.Contains("ok"), ms = sw.ElapsedMilliseconds, model = Settings.ModelFor(p), reply = App.Cut(text.Trim(), 120) });
});

// ---------- «شوفني لابسه»: صورتك + قطع الطقم ← صورة ليك لابسه (Gemini) ----------
app.MapPost("/api/tryon", async (HttpContext ctx, TryOnReq b) =>
{
    var uid = await App.RequireUser(ctx);
    var glasses = b.Glasses is "eye" or "sun" ? b.Glasses : "none";
    var ids = (b.Ids ?? new()).Where(App.IsId).Distinct().Take(6).ToList();
    if (ids.Count < 2) return Err(400, "اختار طقم الأول.");
    await using var c = await Db.Open();
    string? face = null, body = null;
    await using (var r = await Db.Cmd(c, "SELECT face_image, body_image FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteReaderAsync())
        if (await r.ReadAsync()) { face = r.IsDBNull(0) ? null : r.GetString(0); body = r.IsDBNull(1) ? null : r.GetString(1); }
    if (body == null) return Err(400, "ارفع صورتك الكاملة الأول من «صوري».");

    var pieces = new List<ItemOut>();
    foreach (var id in ids) { var it = await Db.FindItem(c, id, uid); if (it?.image != null) pieces.Add(it); }
    if (pieces.Count < 2) return Err(400, "قطع الطقم مش لاقيها.");

    var key = App.Sha(string.Join(",", pieces.Select(p => p.id + ":" + p.image).OrderBy(x => x)) + "|" + glasses + "|" + body + "|" + face);
    if (b.Fresh != true)
    {
        var cached = await Db.Cmd(c, "SELECT image FROM dl_tryons WHERE user_id=@u AND k=@k", ("@u", uid), ("@k", key)).ExecuteScalarAsync() as string;
        if (cached != null) return Results.Json(new { image = cached, cached = true });
    }
    if (!await Db.UseOnce(uid)) return Err(429, $"خلصت طلبات النهارده ({App.Daily}). كمّل بكرة.");

    async Task<(byte[] data, string mime)?> Load(string? imgId)
    {
        if (imgId == null) return null;
        var f = (string?)await Db.Cmd(c, "SELECT [file] FROM dl_images WHERE id=@i AND user_id=@u", ("@i", imgId), ("@u", uid)).ExecuteScalarAsync();
        if (f == null) return null;
        var path = Path.Combine(App.ImagesDir, f);
        if (!File.Exists(path)) return null;
        var data = await File.ReadAllBytesAsync(path);
        return (data, App.ImageMime(data) ?? "image/jpeg");
    }
    var images = new List<(byte[] data, string mime)>();
    var bodyImg = await Load(body); if (bodyImg == null) return Err(400, "صورتك الكاملة مش لاقيها، ارفعها تاني من «صوري».");
    images.Add(bodyImg.Value);
    var faceImg = await Load(face); if (faceImg != null) images.Add(faceImg.Value);
    var names = new List<string>();
    foreach (var p in pieces) { var im = await Load(p.image); if (im != null) { images.Add(im.Value); names.Add($"{Seed.English(p.category)} ({p.desc}, color {p.color})"); } }

    var glassesText = glasses switch
    {
        "eye" => "He wears thin modern prescription eyeglasses with clear lenses.",
        "sun" => "He wears stylish dark sunglasses.",
        _ => "He wears no glasses.",
    };
    var prompt =
        "Create one photorealistic full-length fashion photo of the SAME man shown in image 1 (full body)" + (faceImg != null ? " and image 2 (face close-up)" : "") + ". " +
        "Keep his exact face, hairstyle, beard, skin tone, height and body shape; he must be clearly recognisable. " +
        $"Dress him in exactly these garments, shown in the following images in order: {string.Join("; ", names)}. Match each garment's colour and style faithfully; shirt tucked in, belt visible if given. " +
        glassesText + " " +
        "Pose: standing facing the camera, relaxed and confident, one hand in his trouser pocket, framed from head to shoes. " +
        "Background: plain light grey studio wall, soft natural light. No text, no logos, no watermark.";
    var png = await Ai.Image(prompt, images);
    var newId = App.NewId(); var file = newId + (App.ImageMime(png) == "image/png" ? ".png" : ".jpg");
    await File.WriteAllBytesAsync(Path.Combine(App.ImagesDir, file), png);
    await Db.Cmd(c, @"INSERT INTO dl_images(id,user_id,[file],created) VALUES(@i,@u,@f,SYSUTCDATETIME());
DELETE FROM dl_tryons WHERE user_id=@u AND k=@k;
INSERT INTO dl_tryons(user_id,k,image,created) VALUES(@u,@k,@i,SYSUTCDATETIME());", ("@i", newId), ("@u", uid), ("@f", file), ("@k", key)).ExecuteNonQueryAsync();
    return Results.Json(new { image = newId, cached = false });
});

// ---------- Claude ----------
app.MapPost("/api/analyze", async (HttpContext ctx) =>
{
    var uid = await App.RequireUser(ctx);
    var buf = await App.ReadBody(ctx, App.MaxImg);
    var mime = App.ImageMime(buf) ?? throw new ApiError(415, "الملف مش صورة.");
    if (!await Db.UseOnce(uid)) return Err(429, $"خلصت التحليلات بتاعة النهارده ({App.Daily}). كمّل بكرة.");
    if (App.Mock) return Results.Json(new { items = Claude.Clean(JsonDocument.Parse(Claude.MockPieces).RootElement) });
    var res = await Ai.Ask(Claude.VisionPrompt, buf, mime, 2000);
    return Results.Json(new { items = res is JsonElement e && e.TryGetProperty("items", out var arr) ? Claude.Clean(arr) : new List<object>() });
});

app.MapPost("/api/advice", async (HttpContext ctx, AdviceReq b) =>
{
    var uid = await App.RequireUser(ctx);
    if (!await Db.UseOnce(uid)) return Err(429, "خلصت طلبات النهارده.");
    if (App.Mock) return Results.Json(new { items = new[] { new { category = "shirt", color_name = "بنفسجي فاتح", title = "قميص موف", why = "هيكسر الرمادي والكحلي اللي عندك" } } });
    var inv = App.Cut(b.Inventory, 6000); var liked = App.Cut(b.Liked, 3000);
    var prompt = $"You are a men's personal stylist. Here is the user's wardrobe:\n{(inv == "" ? "(فاضي)" : inv)}\n\nItems they liked in photos but don't own:\n{(liked == "" ? "(مفيش)" : liked)}\n\n" +
        "Recommend the 4 most valuable pieces to buy next: fill real gaps, add variety (avoid near-duplicates of what they own), and combine with many existing pieces. " +
        "Allowed categories: shirt, jacket, vest, pants, shoes, belt. Reply ONLY JSON: {\"items\":[{\"category\":\"shirt|jacket|vest|pants|shoes|belt\",\"color_name\":\"اسم اللون بالعربي\",\"title\":\"اسم القطعة بالعامية المصرية\",\"why\":\"سبب في جملة قصيرة بالعامية المصرية\"}]}";
    var res = await Ai.Ask(prompt, null, null, 1200);
    var outList = new List<object>();
    if (res is JsonElement e && e.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        foreach (var x in arr.EnumerateArray().Take(6))
        {
            var cat = Claude.Str(x, "category");
            if (!App.Cats.Contains(cat)) continue;
            outList.Add(new { category = cat, color_name = App.Cut(Claude.Str(x, "color_name"), 30), title = App.Cut(Claude.Str(x, "title"), 60), why = App.Cut(Claude.Str(x, "why"), 160) });
        }
    return Results.Json(new { items = outList });
});

app.MapGet("/api/weather", async (HttpContext ctx, string? city, double? lat, double? lon) =>
{
    await App.RequireUser(ctx);
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    try
    {
        string name;
        if (lat is double la && lon is double lo && la is >= -90 and <= 90 && lo is >= -180 and <= 180)
        {
            // من الـ GPS: نجيب اسم المدينة من OpenStreetMap
            name = "مكانك";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=10&accept-language=ar&lat={la.ToString(inv)}&lon={lo.ToString(inv)}");
                req.Headers.UserAgent.ParseAdd("Dolaby/1.0 (outfit.premiumasp.net)");
                using var res = await App.Http.SendAsync(req);
                using var g = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                if (g.RootElement.TryGetProperty("address", out var ad))
                    foreach (var k in new[] { "city", "town", "village", "county", "state" })
                        if (ad.TryGetProperty(k, out var v) && v.GetString() is string sv && sv != "") { name = sv; break; }
            }
            catch { }
            lat = Math.Round(la, 3); lon = Math.Round(lo, 3);
        }
        else
        {
            city = App.Cut(city, 80); if (city == "") city = "الرياض";
            using var g = JsonDocument.Parse(await App.Http.GetStringAsync($"https://geocoding-api.open-meteo.com/v1/search?count=1&language=ar&name={Uri.EscapeDataString(city)}"));
            if (!g.RootElement.TryGetProperty("results", out var rs) || rs.GetArrayLength() == 0) return Err(404, "مالقيتش المدينة دي.");
            var pl = rs[0];
            lat = pl.GetProperty("latitude").GetDouble(); lon = pl.GetProperty("longitude").GetDouble();
            name = pl.GetProperty("name").GetString() ?? city;
        }
        using var w = JsonDocument.Parse(await App.Http.GetStringAsync($"https://api.open-meteo.com/v1/forecast?latitude={lat!.Value.ToString(inv)}&longitude={lon!.Value.ToString(inv)}&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1"));
        var d = w.RootElement.GetProperty("daily");
        double max = d.GetProperty("temperature_2m_max")[0].GetDouble(), min = d.GetProperty("temperature_2m_min")[0].GetDouble();
        return Results.Json(new { city = name, temp = (int)Math.Round((max + min) / 2), max, min });
    }
    catch (ApiError) { throw; }
    catch { return Err(502, "مش قادر أجيب الطقس دلوقتي."); }
});

app.Run();

static IResult Err(int code, string msg) => Results.Json(new { error = msg }, statusCode: code);

// ======================================================================
record AuthReq(string? Email, string? Password, bool? Remember);
record ForgotReq(string? Email);
record ResetReq(string? Token, string? Password);
record ProfileReq(string? Face, string? Body, string? HomeName, string? ResName, string? CurLoc, Dictionary<string, Dictionary<string, string>?>? Model, Dictionary<string, int>? Wash);
record AdminReq(string? Provider, Dictionary<string, string?>? Models, Dictionary<string, string?>? Keys, int? Daily, bool? AllowSignup, string? ImageModel);
record TestReq(string? Provider);
record TryOnReq(List<string>? Ids, string? Glasses, bool? Fresh);
record ItemReq(string? Kind, string? Category, string? Color, string? Pattern, string? Desc, string? Image, string? Source, string? Loc, bool? Force);
record PatchReq(string? Kind, string? Category, string? Loc);
record WornReq(string? Day, List<string>? Ids);
record LaundryReq(List<string>? Ids, bool? Dirty, string? Action, string? Day);
record AdviceReq(string? Inventory, string? Liked);
// أسماء الحقول بالحروف الصغيرة عشان الـ JSON يطلع زي نسخة Node بالظبط
record ItemOut(string id, string kind, string category, string color, string pattern, string desc, string? image, string? source, string added, string? loc, int wears = 0, bool dirty = false, string? sent = null);

record SeedItem(string File, string Cat, string Color, string Pattern, string Desc);
static class Seed
{
    public static string English(string cat) => cat switch { "shirt" => "shirt", "jacket" => "sweater/jacket", "vest" => "vest", "pants" => "trousers", "shoes" => "shoes", "belt" => "belt", _ => cat };
    public static readonly SeedItem[] Items =
    {
        new("pants_beige.jpg", "pants", "#d6c4a3", "solid", "بنطلون بيج"),
        new("pants_lightgrey.jpg", "pants", "#bdbdbd", "solid", "بنطلون رمادي فاتح"),
        new("pants_black.jpg", "pants", "#1e1e1e", "solid", "بنطلون أسود"),
        new("pants_olive.jpg", "pants", "#5f6b3e", "solid", "بنطلون أخضر زيتوني"),
        new("shirt_black.jpg", "shirt", "#1b1b1b", "solid", "قميص أسود"),
        new("shirt_white.jpg", "shirt", "#f6f6f4", "solid", "قميص أبيض"),
        new("shirt_yellow.jpg", "shirt", "#e8c547", "solid", "قميص أصفر"),
        new("shirt_red.jpg", "shirt", "#b3262e", "solid", "قميص أحمر"),
        new("shoes_black.jpg", "shoes", "#181818", "solid", "جزمة سودا"),
        new("shoes_white.jpg", "shoes", "#f3f3f1", "solid", "جزمة بيضا"),
        new("shoes_camel.jpg", "shoes", "#c19a6b", "solid", "جزمة جملي"),
        new("shoes_brown.jpg", "shoes", "#6b4226", "solid", "جزمة بني"),
        new("belt_black.jpg", "belt", "#171717", "solid", "حزام أسود"),
        new("belt_brown.jpg", "belt", "#6b4226", "solid", "حزام بني"),
        new("jacket_navy.jpg", "jacket", "#1f2a44", "solid", "جاكت كحلي"),
        new("jacket_grey.jpg", "jacket", "#6f7378", "solid", "جاكت رمادي"),
        new("jacket_camel.jpg", "jacket", "#a8875e", "solid", "جاكت جملي"),
        new("jacket_black.jpg", "jacket", "#1c1c1c", "solid", "جاكت أسود"),
        new("vest_navy.jpg", "vest", "#1f2a44", "solid", "فيست كحلي"),
        new("vest_grey.jpg", "vest", "#6f7378", "solid", "فيست رمادي"),
        new("vest_black.jpg", "vest", "#1c1c1c", "solid", "فيست أسود"),
    };

}

class ApiError : Exception { public int Status { get; } public ApiError(int s, string m) : base(m) { Status = s; } }

static class App
{
    public static string ConnStr = "", ApiKey = "", Model = "", ImagesDir = "";
    public static string? SetupError;
    public static volatile bool Ready;
    static readonly SemaphoreSlim setupLock = new(1, 1);
    static DateTime lastTry = DateTime.MinValue;

    // بيعمل الجداول أول مرة؛ لو الداتا بيز مش متاحة بيعيد المحاولة كل 10 ثواني بدل ما الموقع يقع
    public static async Task<bool> TrySetup()
    {
        if (Ready) return true;
        if (ConnStr == "") return false;
        await setupLock.WaitAsync();
        try
        {
            if (Ready) return true;
            if (DateTime.UtcNow - lastTry < TimeSpan.FromSeconds(10)) return false;
            lastTry = DateTime.UtcNow;
            await Db.EnsureSchema();
            await Settings.Load();
            Ready = true; SetupError = null;
            return true;
        }
        catch (SqlException e) when (e.Number == 18456) { SetupError = "الداتا بيز رفضت الدخول: اتأكد من DB_USER و DB_PASSWORD في web.config."; return false; }
        catch (Exception e) { SetupError = "مش قادر أوصل للداتا بيز: " + e.Message; return false; }
        finally { setupLock.Release(); }
    }
    public static int Daily = 40;
    public static bool AllowSignup = true, Mock;
    public const int MaxImg = 15 * 1024 * 1024;
    public static readonly HashSet<string> Cats = new() { "shirt", "jacket", "vest", "pants", "shoes", "belt" };
    public static readonly HashSet<string> Patterns = new() { "solid", "striped", "checked", "printed", "textured", "" };
    public static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };
    static readonly ConcurrentDictionary<string, Queue<DateTime>> hits = new();

    public static string NewId(int bytes = 12) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    public static bool IsId(string? s) => s != null && Regex.IsMatch(s, "^[0-9a-f]{24}$");
    public static bool IsHex(string? s) => s != null && Regex.IsMatch(s, "^#[0-9a-fA-F]{6}$");
    public static string Cut(string? s, int n) => s == null ? "" : s.Length > n ? s[..n] : s;
    public static string Today() => DateTime.UtcNow.ToString("yyyy-MM-dd");
    public static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    public static string PublicUrl = "";
    public static string SiteUrl(HttpContext ctx) => PublicUrl != "" ? PublicUrl.TrimEnd('/') : $"{ctx.Request.Scheme}://{ctx.Request.Host}";

    public static bool Limited(string key, int max, TimeSpan win)
    {
        var q = hits.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (q)
        {
            var now = DateTime.UtcNow;
            while (q.Count > 0 && now - q.Peek() > win) q.Dequeue();
            q.Enqueue(now);
            return q.Count > max;
        }
    }

    public static string? TokenOf(HttpContext ctx)
    {
        var a = ctx.Request.Headers.Authorization.ToString();
        string? t = a.StartsWith("Bearer ") ? a[7..] : ctx.Request.Query["t"].ToString();
        return t != null && Regex.IsMatch(t, "^[0-9a-f]{64}$") ? t : null;
    }
    public static async Task<string?> UserOf(HttpContext ctx)
    {
        var t = TokenOf(ctx); if (t == null) return null;
        await using var c = await Db.Open();
        var uid = await Db.Cmd(c, "SELECT user_id FROM dl_sessions WHERE token=@t AND (expires IS NULL OR expires > SYSUTCDATETIME())", ("@t", t)).ExecuteScalarAsync() as string;
        // «تذكرني»: طول ما انت بتستخدم التطبيق، الجلسة بتتمد 90 يوم من آخر استخدام
        if (uid != null)
            await Db.Cmd(c, "UPDATE dl_sessions SET expires=DATEADD(day,90,SYSUTCDATETIME()) WHERE token=@t AND expires < DATEADD(day,80,SYSUTCDATETIME()) AND DATEDIFF(day,created,expires) >= 30", ("@t", t)).ExecuteNonQueryAsync();
        return uid;
    }
    public static async Task<string> RequireUser(HttpContext ctx) => await UserOf(ctx) ?? throw new ApiError(401, "لازم تسجل دخول.");
    public static async Task<bool> IsAdmin(string uid)
    {
        await using var c = await Db.Open();
        return await Db.Cmd(c, "SELECT TOP 1 id FROM dl_users ORDER BY created, id").ExecuteScalarAsync() as string == uid;
    }
    public static async Task<string> RequireAdmin(HttpContext ctx)
    {
        var uid = await RequireUser(ctx);
        return await IsAdmin(uid) ? uid : throw new ApiError(403, "الصفحة دي للأدمن بس.");
    }

    public static async Task<byte[]> ReadBody(HttpContext ctx, int limit)
    {
        using var ms = new MemoryStream();
        var buf = new byte[81920]; int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > limit) throw new ApiError(413, "الملف كبير قوي.");
        }
        return ms.ToArray();
    }
    public static string? ImageMime(byte[] b)
    {
        if (b.Length < 12) return null;
        if (b[0] == 0xFF && b[1] == 0xD8) return "image/jpeg";
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
        if (Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "WEBP") return "image/webp";
        return null;
    }
}

static class Colors
{
    static double Lin(double c) => c > 0.04045 ? Math.Pow((c + 0.055) / 1.055, 2.4) : c / 12.92;
    static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
    public static (double L, double A, double B) Lab(string hex)
    {
        if (!App.IsHex(hex)) hex = "#888888";
        double r = Lin(Convert.ToInt32(hex.Substring(1, 2), 16) / 255.0), g = Lin(Convert.ToInt32(hex.Substring(3, 2), 16) / 255.0), b = Lin(Convert.ToInt32(hex.Substring(5, 2), 16) / 255.0);
        double x = F((r * .4124 + g * .3576 + b * .1805) / .95047), y = F(r * .2126 + g * .7152 + b * .0722), z = F((r * .0193 + g * .1192 + b * .9505) / 1.08883);
        return (116 * y - 16, 500 * (x - y), 200 * (y - z));
    }
    public static double DeltaE(string a, string b)
    {
        var p = Lab(a); var q = Lab(b);
        return Math.Sqrt(Math.Pow(p.L - q.L, 2) + Math.Pow(p.A - q.A, 2) + Math.Pow(p.B - q.B, 2));
    }
}

static class Settings
{
    public static readonly string[] Providers = { "claude", "gemini", "openai" };
    public static readonly Dictionary<string, string> Labels = new() { ["claude"] = "Claude", ["gemini"] = "Gemini", ["openai"] = "ChatGPT" };
    static readonly Dictionary<string, string> DefaultModels = new() { ["claude"] = "claude-sonnet-5-5", ["gemini"] = "gemini-2.5-flash", ["openai"] = "gpt-5-mini" };
    public static IDataProtector? Prot;
    public static string Provider = "claude";
    public static string ImageModel = "gemini-2.5-flash-image";
    static Dictionary<string, string> models = new(), keys = new();

    public static string ModelFor(string p) => models.TryGetValue(p, out var m) ? m : p == "claude" && App.Model != "" ? App.Model : DefaultModels[p];
    public static string KeyFor(string p) => keys.TryGetValue(p, out var k) ? k : p == "claude" ? App.ApiKey : "";
    static string Mask(string k) => k.Length < 8 ? "••••" : "••••" + k[^4..];

    public static object Public() => new
    {
        provider = Provider, daily = App.Daily, allowSignup = App.AllowSignup, imageModel = ImageModel,
        providers = Providers.Select(p => new
        {
            id = p, label = Labels[p], model = ModelFor(p),
            key = KeyFor(p) == "" ? null : Mask(KeyFor(p)),
            keySource = keys.ContainsKey(p) ? "dashboard" : KeyFor(p) != "" ? "config" : "none",
        }),
    };

    public static async Task Load()
    {
        await using var c = await Db.Open();
        var all = new Dictionary<string, string>();
        await using (var r = await Db.Cmd(c, "SELECT k, v FROM dl_settings").ExecuteReaderAsync())
            while (await r.ReadAsync()) all[r.GetString(0)] = r.GetString(1);
        models = new(); keys = new();
        foreach (var p in Providers)
        {
            if (all.TryGetValue("model_" + p, out var m)) models[p] = m;
            if (all.TryGetValue("key_" + p, out var k)) { try { keys[p] = Prot!.Unprotect(k); } catch { /* مفتاح التشفير اتغيّر: لازم يتحط تاني */ } }
        }
        if (all.TryGetValue("provider", out var pr) && Providers.Contains(pr)) Provider = pr;
        ImageModel = all.TryGetValue("model_gemini_image", out var im) ? im : "gemini-2.5-flash-image";
        if (all.TryGetValue("daily", out var d) && int.TryParse(d, out var dn)) App.Daily = dn;
        if (all.TryGetValue("allow_signup", out var a)) App.AllowSignup = a == "1";
    }
    public static async Task Save(string k, string v)
    {
        await using var c = await Db.Open();
        await Db.Cmd(c, "UPDATE dl_settings SET v=@v WHERE k=@k; IF @@ROWCOUNT=0 INSERT INTO dl_settings(k,v) VALUES(@k,@v);", ("@k", k), ("@v", v)).ExecuteNonQueryAsync();
    }
    public static async Task Delete(string k)
    {
        await using var c = await Db.Open();
        await Db.Cmd(c, "DELETE FROM dl_settings WHERE k=@k", ("@k", k)).ExecuteNonQueryAsync();
    }
}

// موديل واحد بنكلمه حسب الإعدادات: Claude أو Gemini أو ChatGPT
static class Ai
{
    static readonly JsonSerializerOptions Raw = new();

    public static async Task<JsonElement?> Ask(string prompt, byte[]? img, string? mime, int maxTokens)
    {
        var text = await AskRaw(prompt, img, mime, maxTokens, null);
        var m = Regex.Match(text, @"\{[\s\S]*\}");
        if (!m.Success) return null;
        try { using var j = JsonDocument.Parse(m.Value); return j.RootElement.Clone(); } catch { return null; }
    }

    // توليد صورة بـ Gemini (الصورة الوحيدة المدعومة دلوقتي)
    public static async Task<byte[]> Image(string prompt, List<(byte[] data, string mime)> images)
    {
        var key = Settings.KeyFor("gemini");
        if (string.IsNullOrWhiteSpace(key)) throw new ApiError(503, "الميزة دي محتاجة مفتاح Gemini. حطه من «الإدارة».");
        var model = Settings.ImageModel;
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
        req.Headers.Add("x-goog-api-key", key);
        var parts = new List<object>();
        foreach (var (data, mime) in images) parts.Add(new { inline_data = new { mime_type = mime, data = Convert.ToBase64String(data) } });
        parts.Add(new { text = prompt });
        req.Content = JsonContent.Create(new { contents = new[] { new { role = "user", parts } }, generationConfig = new { responseModalities = new[] { "TEXT", "IMAGE" } } }, options: Raw);
        using var res = await App.Http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Gemini image {(int)res.StatusCode}: {App.Cut(body, 400)}");
            var why = (int)res.StatusCode switch { 401 or 403 => "المفتاح غلط أو مالوش صلاحية", 404 => $"موديل الصور «{model}» مش موجود", 429 => "الرصيد أو الحد خلص (فعّل الدفع في Google AI Studio)", 400 => "الطلب اترفض", _ => "الخدمة مش متاحة دلوقتي" };
            throw new ApiError(502, $"Gemini: {why} ({(int)res.StatusCode}).");
        }
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out var cs) && cs.GetArrayLength() > 0 && cs[0].TryGetProperty("content", out var cc) && cc.TryGetProperty("parts", out var ps))
            foreach (var part in ps.EnumerateArray())
                if ((part.TryGetProperty("inlineData", out var d) || part.TryGetProperty("inline_data", out d)) && d.TryGetProperty("data", out var b64))
                    return Convert.FromBase64String(b64.GetString() ?? "");
        throw new ApiError(502, "Gemini مارجعش صورة (ممكن رفض الطلب). جرّب تاني أو غيّر الصور.");
    }

    public static async Task<string> AskRaw(string prompt, byte[]? img, string? mime, int maxTokens, string? provider)
    {
        var p = provider ?? Settings.Provider;
        var key = Settings.KeyFor(p); var model = Settings.ModelFor(p); var label = Settings.Labels[p];
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith("PUT-")) throw new ApiError(503, $"مفيش مفتاح API لـ {label}. حطه من «الإدارة».");
        using var req = new HttpRequestMessage(HttpMethod.Post, p switch
        {
            "openai" => "https://api.openai.com/v1/chat/completions",
            "gemini" => $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent",
            _ => "https://api.anthropic.com/v1/messages",
        });
        var b64 = img == null ? null : Convert.ToBase64String(img);
        if (p == "openai")
        {
            req.Headers.Add("Authorization", "Bearer " + key);
            var parts = new List<object> { new { type = "text", text = prompt } };
            if (b64 != null) parts.Add(new { type = "image_url", image_url = new { url = $"data:{mime};base64,{b64}" } });
            req.Content = JsonContent.Create(new { model, max_completion_tokens = maxTokens * 3, messages = new[] { new { role = "user", content = parts } } }, options: Raw);
        }
        else if (p == "gemini")
        {
            req.Headers.Add("x-goog-api-key", key);
            var parts = new List<object>();
            if (b64 != null) parts.Add(new { inline_data = new { mime_type = mime, data = b64 } });
            parts.Add(new { text = prompt });
            req.Content = JsonContent.Create(new { contents = new[] { new { role = "user", parts } }, generationConfig = new { maxOutputTokens = maxTokens * 4 } }, options: Raw);
        }
        else
        {
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", "2023-06-01");
            var content = new List<object>();
            if (b64 != null) content.Add(new { type = "image", source = new { type = "base64", media_type = mime, data = b64 } });
            content.Add(new { type = "text", text = prompt });
            req.Content = JsonContent.Create(new { model, max_tokens = maxTokens, messages = new[] { new { role = "user", content } } }, options: Raw);
        }
        using var res = await App.Http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"{label} API {(int)res.StatusCode}: {App.Cut(body, 400)}");
            var why = (int)res.StatusCode switch
            {
                401 or 403 => "المفتاح غلط أو مالوش صلاحية",
                404 => $"اسم الموديل «{model}» مش موجود",
                429 => "الرصيد أو الحد خلص",
                400 => "الطلب اترفض (غالباً اسم الموديل أو الرصيد)",
                _ => "الخدمة مش متاحة دلوقتي",
            };
            throw new ApiError(502, $"{label}: {why} ({(int)res.StatusCode}).");
        }
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement; var sb = new StringBuilder();
        if (p == "openai")
        {
            if (root.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0 && ch[0].GetProperty("message").TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
                sb.Append(ct.GetString());
        }
        else if (p == "gemini")
        {
            if (root.TryGetProperty("candidates", out var cs) && cs.GetArrayLength() > 0 && cs[0].TryGetProperty("content", out var cc) && cc.TryGetProperty("parts", out var ps))
                foreach (var part in ps.EnumerateArray()) if (part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
        }
        else if (root.TryGetProperty("content", out var arr))
            foreach (var part in arr.EnumerateArray())
                if (part.TryGetProperty("type", out var t) && t.GetString() == "text") sb.Append(part.GetProperty("text").GetString());
        return sb.ToString();
    }
}

static class Mailer
{
    public static string Host = "", User = "", Pass = "", From = "";
    public static int Port = 587;
    public static bool Enabled => Host != "" && From != "" && !Host.StartsWith("PUT-") && !Pass.StartsWith("PUT-");
    public static async Task Send(string to, string subject, string html)
    {
        using var client = new SmtpClient(Host, Port) { EnableSsl = true, Credentials = new NetworkCredential(User, Pass) };
        using var msg = new MailMessage(new MailAddress(From, "دولابي"), new MailAddress(to)) { Subject = subject, Body = html, IsBodyHtml = true };
        await client.SendMailAsync(msg);
    }
}

static class Pw
{
    const int Iter = 120_000;
    public static string Hash(string p)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var h = Rfc2898DeriveBytes.Pbkdf2(p, salt, Iter, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iter}${Convert.ToBase64String(salt)}${Convert.ToBase64String(h)}";
    }
    public static bool Check(string p, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        var h = Rfc2898DeriveBytes.Pbkdf2(p, Convert.FromBase64String(parts[2]), int.Parse(parts[1]), HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(parts[3]));
    }
}

static class Db
{
    public const string ItemCols = "id, kind, category, color, pattern, descr, image, source, added, loc, wears, dirty, sent";

    public static async Task<SqlConnection> Open() { var c = new SqlConnection(App.ConnStr); await c.OpenAsync(); return c; }

    public static SqlCommand Cmd(SqlConnection c, string sql, params (string name, object? value)[] ps)
    {
        var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public static ItemOut ReadItem(SqlDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new ItemOut(r.GetString(0), S(1) ?? "item", S(2) ?? "shirt", S(3) ?? "#888888", S(4) ?? "", S(5) ?? "", S(6), S(7), S(8) ?? "", S(9), r.IsDBNull(10) ? 0 : r.GetInt32(10), !r.IsDBNull(11) && r.GetBoolean(11), r.IsDBNull(12) ? null : r.GetString(12));
    }

    public static async Task<object> Profile(SqlConnection c, string uid)
    {
        await using var r = await Cmd(c, "SELECT face_image, body_image, home_name, res_name, cur_loc, model_json, wash_json FROM dl_users WHERE id=@u", ("@u", uid)).ExecuteReaderAsync();
        if (!await r.ReadAsync()) return new { };
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        Dictionary<string, Dictionary<string, string>>? model = null;
        if (S(5) is string mj) { try { model = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(mj); } catch { } }
        return new { face = S(0), body = S(1), homeName = S(2), resName = S(3), curLoc = S(4), model, wash = Wash(S(6)) };
    }

    // كل نوع يدخل سلة الغسيل بعد كام لبسة (0 = مابيتغسلش)
    public static readonly Dictionary<string, int> WashDefaults = new() { ["shirt"] = 1, ["pants"] = 5, ["jacket"] = 7, ["vest"] = 5, ["shoes"] = 0, ["belt"] = 0 };
    public static Dictionary<string, int> Wash(string? json)
    {
        var w = new Dictionary<string, int>(WashDefaults);
        if (json != null) { try { foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new()) if (w.ContainsKey(k) && v is >= 0 and <= 7) w[k] = v; } catch { } }
        return w;
    }

    public static async Task<ItemOut?> FindItem(SqlConnection c, string id, string uid)
    {
        await using var r = await Cmd(c, $"SELECT {ItemCols} FROM dl_items WHERE id=@i AND user_id=@u", ("@i", id), ("@u", uid)).ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadItem(r) : null;
    }

    public static async Task<bool> UseOnce(string uid)
    {
        await using var c = await Open();
        var r = await Cmd(c, @"DECLARE @r int = 0;
DELETE FROM dl_usage WHERE user_id=@u AND day<@d;
UPDATE dl_usage SET n=n+1 WHERE user_id=@u AND day=@d AND n<@max; SET @r=@@ROWCOUNT;
IF @r=0 AND NOT EXISTS(SELECT 1 FROM dl_usage WHERE user_id=@u AND day=@d)
BEGIN INSERT INTO dl_usage(user_id,day,n) VALUES(@u,@d,1); SET @r=1; END
SELECT @r;", ("@u", uid), ("@d", App.Today()), ("@max", App.Daily)).ExecuteScalarAsync();
        return Convert.ToInt32(r) > 0;
    }

    // بيعمل الجداول لوحده أول مرة (كلها بتبدأ بـ dl_ عشان ماتتلخبطش مع حاجة تانية في نفس الداتا بيز)
    public static async Task EnsureSchema()
    {
        await using var c = await Open();
        await Cmd(c, @"
IF OBJECT_ID('dbo.dl_users') IS NULL CREATE TABLE dbo.dl_users(
  id CHAR(24) NOT NULL PRIMARY KEY, email NVARCHAR(200) NOT NULL UNIQUE, pass NVARCHAR(200) NOT NULL, created DATETIME2 NOT NULL);
IF OBJECT_ID('dbo.dl_sessions') IS NULL CREATE TABLE dbo.dl_sessions(
  token CHAR(64) NOT NULL PRIMARY KEY, user_id CHAR(24) NOT NULL, created DATETIME2 NOT NULL);
IF OBJECT_ID('dbo.dl_images') IS NULL CREATE TABLE dbo.dl_images(
  id CHAR(24) NOT NULL PRIMARY KEY, user_id CHAR(24) NOT NULL, [file] NVARCHAR(100) NOT NULL, created DATETIME2 NOT NULL);
IF OBJECT_ID('dbo.dl_items') IS NULL CREATE TABLE dbo.dl_items(
  seq INT IDENTITY(1,1) NOT NULL, id CHAR(24) NOT NULL PRIMARY KEY, user_id CHAR(24) NOT NULL,
  kind VARCHAR(10) NOT NULL, category VARCHAR(10) NOT NULL, color VARCHAR(7) NOT NULL, pattern VARCHAR(10) NOT NULL,
  descr NVARCHAR(100) NOT NULL, image CHAR(24) NULL, source CHAR(24) NULL, added VARCHAR(10) NOT NULL);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='ix_dl_items_user') CREATE INDEX ix_dl_items_user ON dbo.dl_items(user_id);
IF OBJECT_ID('dbo.dl_worn') IS NULL CREATE TABLE dbo.dl_worn(
  user_id CHAR(24) NOT NULL, day VARCHAR(10) NOT NULL, ids NVARCHAR(400) NOT NULL, PRIMARY KEY(user_id, day));
IF OBJECT_ID('dbo.dl_usage') IS NULL CREATE TABLE dbo.dl_usage(
  user_id CHAR(24) NOT NULL, day VARCHAR(10) NOT NULL, n INT NOT NULL, PRIMARY KEY(user_id, day));
IF OBJECT_ID('dbo.dl_resets') IS NULL CREATE TABLE dbo.dl_resets(
  token_hash CHAR(64) NOT NULL PRIMARY KEY, user_id CHAR(24) NOT NULL, expires DATETIME2 NOT NULL);
IF COL_LENGTH('dbo.dl_sessions','expires') IS NULL ALTER TABLE dbo.dl_sessions ADD expires DATETIME2 NULL;
IF COL_LENGTH('dbo.dl_users','face_image') IS NULL ALTER TABLE dbo.dl_users ADD face_image CHAR(24) NULL;
IF COL_LENGTH('dbo.dl_users','body_image') IS NULL ALTER TABLE dbo.dl_users ADD body_image CHAR(24) NULL;
IF COL_LENGTH('dbo.dl_items','loc') IS NULL ALTER TABLE dbo.dl_items ADD loc VARCHAR(10) NULL;
IF COL_LENGTH('dbo.dl_users','home_name') IS NULL ALTER TABLE dbo.dl_users ADD home_name NVARCHAR(40) NULL;
IF COL_LENGTH('dbo.dl_users','res_name') IS NULL ALTER TABLE dbo.dl_users ADD res_name NVARCHAR(40) NULL;
IF COL_LENGTH('dbo.dl_users','cur_loc') IS NULL ALTER TABLE dbo.dl_users ADD cur_loc VARCHAR(10) NULL;
IF COL_LENGTH('dbo.dl_users','model_json') IS NULL ALTER TABLE dbo.dl_users ADD model_json NVARCHAR(MAX) NULL;
IF COL_LENGTH('dbo.dl_users','wash_json') IS NULL ALTER TABLE dbo.dl_users ADD wash_json NVARCHAR(200) NULL;
IF COL_LENGTH('dbo.dl_items','wears') IS NULL ALTER TABLE dbo.dl_items ADD wears INT NOT NULL CONSTRAINT df_dl_items_wears DEFAULT 0;
IF COL_LENGTH('dbo.dl_items','sent') IS NULL ALTER TABLE dbo.dl_items ADD sent VARCHAR(10) NULL;
IF COL_LENGTH('dbo.dl_items','dirty') IS NULL ALTER TABLE dbo.dl_items ADD dirty BIT NOT NULL CONSTRAINT df_dl_items_dirty DEFAULT 0;
IF OBJECT_ID('dbo.dl_tryons') IS NULL CREATE TABLE dbo.dl_tryons(user_id CHAR(24) NOT NULL, k CHAR(64) NOT NULL, image CHAR(24) NOT NULL, created DATETIME2 NOT NULL, PRIMARY KEY(user_id, k));
IF OBJECT_ID('dbo.dl_settings') IS NULL CREATE TABLE dbo.dl_settings(k NVARCHAR(50) NOT NULL PRIMARY KEY, v NVARCHAR(MAX) NOT NULL);
").ExecuteNonQueryAsync();
        // جلسات قديمة منتهية
        await Cmd(c, "DELETE FROM dl_sessions WHERE expires < SYSUTCDATETIME()").ExecuteNonQueryAsync();
    }
}

static class Claude
{
    public const string VisionPrompt = @"You detect clothing in a photo. List every visible clothing piece of ONLY these types:
- shirt: shirts, t-shirts, polos (if mostly hidden under a sweater/jacket, box only its visible part)
- jacket: jackets, coats, sweaters, pullovers, cardigans, hoodies (any outer top layer with sleeves), including one carried in the hand
- vest: sleeveless vests / gilets
- pants: trousers, jeans, chinos, shorts
- shoes: ONE box covering both shoes of the same person
- belt: belts (box the visible belt)
Return ONLY JSON, no prose: {""items"":[{""category"":""shirt|jacket|vest|pants|shoes|belt"",""person"":1,""box"":[x1,y1,x2,y2],""color_hex"":""#rrggbb"",""pattern"":""solid|striped|checked|printed|textured"",""desc"":""وصف قصير بالعامية المصرية، مثلاً: قميص لبني مقلم""}]}
box = tight box in normalized 0-1000 coordinates (x across width, y down height). person numbered left to right. color_hex = the garment's main color.";

    public const string MockPieces = @"[
{""category"":""shirt"",""person"":1,""box"":[95,300,315,560],""color_hex"":""#a9c0ea"",""pattern"":""striped"",""desc"":""قميص لبني مقلم""},
{""category"":""pants"",""person"":1,""box"":[130,550,315,880],""color_hex"":""#7b8462"",""pattern"":""solid"",""desc"":""بنطلون زيتي""},
{""category"":""shoes"",""person"":1,""box"":[115,850,240,960],""color_hex"":""#8a4e25"",""pattern"":""solid"",""desc"":""جزمة بني""},
{""category"":""jacket"",""person"":2,""box"":[365,330,620,560],""color_hex"":""#8e8e8e"",""pattern"":""textured"",""desc"":""كنزة رمادي""},
{""category"":""pants"",""person"":2,""box"":[420,550,600,880],""color_hex"":""#1b1b1d"",""pattern"":""solid"",""desc"":""بنطلون أسود""},
{""category"":""shoes"",""person"":2,""box"":[410,850,560,960],""color_hex"":""#151515"",""pattern"":""solid"",""desc"":""جزمة سودا""}]";

    static readonly JsonSerializerOptions Raw = new();   // من غير camelCase: الأسماء تتبعت زي ما هي

    public static async Task<JsonElement?> Ask(object[] content, int maxTokens)
    {
        if (string.IsNullOrWhiteSpace(App.ApiKey)) throw new ApiError(503, "السيرفر مش متظبط فيه مفتاح Claude.");
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", App.ApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = JsonContent.Create(new { model = App.Model, max_tokens = maxTokens, messages = new[] { new { role = "user", content } } }, options: Raw);
        using var res = await App.Http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Claude API {(int)res.StatusCode}: {App.Cut(body, 300)}");
            throw new ApiError(502, "التحليل فشل، جرّب تاني.");
        }
        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        foreach (var part in doc.RootElement.GetProperty("content").EnumerateArray())
            if (part.TryGetProperty("type", out var t) && t.GetString() == "text") sb.Append(part.GetProperty("text").GetString());
        var m = Regex.Match(sb.ToString(), @"\{[\s\S]*\}");
        if (!m.Success) return null;
        try { using var j = JsonDocument.Parse(m.Value); return j.RootElement.Clone(); } catch { return null; }
    }

    public static string Str(JsonElement x, string name) =>
        x.ValueKind == JsonValueKind.Object && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    public static List<object> Clean(JsonElement arr)
    {
        var list = new List<object>();
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var x in arr.EnumerateArray())
        {
            var cat = Str(x, "category");
            if (!App.Cats.Contains(cat) || !x.TryGetProperty("box", out var bx) || bx.ValueKind != JsonValueKind.Array || bx.GetArrayLength() != 4) continue;
            var b = bx.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? Math.Clamp(v.GetDouble(), 0, 1000) : 0).ToArray();
            var box = new[] { Math.Min(b[0], b[2]), Math.Min(b[1], b[3]), Math.Max(b[0], b[2]), Math.Max(b[1], b[3]) };
            if (box[2] - box[0] < 8 || box[3] - box[1] < 8) continue;
            var color = Str(x, "color_hex"); var pattern = Str(x, "pattern");
            int person = x.TryGetProperty("person", out var pv) && pv.ValueKind == JsonValueKind.Number && pv.TryGetInt32(out var pi) ? pi : 0;
            list.Add(new
            {
                category = cat, person, box,
                color_hex = App.IsHex(color) ? color.ToLowerInvariant() : "",
                pattern = App.Patterns.Contains(pattern) ? pattern : "",
                desc = App.Cut(Str(x, "desc"), 60),
            });
        }
        return list;
    }
}
