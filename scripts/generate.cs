// Regenerates every SVG in ../assets for the ElDevFreeman profile README.
//
//   dotnet run scripts/generate.cs             fetch live data, write assets/*.svg + assets/data.json
//   dotnet run scripts/generate.cs --offline   reuse assets/data.json, only re-render
//
// Sources (all public, read-only): the GitHub REST API and the Libreglot course files.
// Set GITHUB_TOKEN for a higher rate limit. If a source fails, the last good value
// in assets/data.json is kept, so one bad night never blanks a card.
//
// No NuGet packages. Needs the .NET 10 SDK or newer.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

const string User = "ElDevFreeman";
const string MainRepo = "ElDevFreeman/Libreglot";
const string CoursesPath = "src/Libreglot.Content/Courses";

var scriptDir = AppContext.GetData("EntryPointFileDirectoryPath") as string
    ?? Path.Combine(Directory.GetCurrentDirectory(), "scripts");
var root = Path.GetFullPath(Path.Combine(scriptDir, ".."));
var assets = Path.Combine(root, "assets");
var fontsDir = Path.Combine(scriptDir, "fonts");
var dataFile = Path.Combine(assets, "data.json");
var avatarCache = Path.Combine(assets, "avatar.jpg");
Directory.CreateDirectory(assets);

var offline = args.Contains("--offline");
var tz = FindTimeZone(Environment.GetEnvironmentVariable("PROFILE_TZ") ?? "America/Monterrey");
var now = DateTimeOffset.UtcNow;
var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);

var data = File.Exists(dataFile)
    ? JsonNode.Parse(File.ReadAllText(dataFile))!.AsObject()
    : new JsonObject();

using var http = new HttpClient();
http.DefaultRequestHeaders.UserAgent.ParseAdd($"{User}-profile-generator");
http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
if (!string.IsNullOrWhiteSpace(token))
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

if (!offline)
{
    await Collect("libreglot", FetchLibreglot);
    await Collect("activity", FetchActivity);
    await Collect("repos", FetchRepos);
    try
    {
        var bytes = await http.GetByteArrayAsync($"https://github.com/{User}.png?size=240");
        await File.WriteAllBytesAsync(avatarCache, bytes);
    }
    catch (Exception e) { Console.Error.WriteLine($"warn: avatar: {e.Message}"); }
}

File.WriteAllText(dataFile, data.ToJsonString(new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
}) + "\n");

var fonts = new Dictionary<string, string>();
foreach (var f in Directory.GetFiles(fontsDir, "*.woff2"))
    fonts[Path.GetFileNameWithoutExtension(f)] = Convert.ToBase64String(File.ReadAllBytes(f));
var avatar = File.Exists(avatarCache) ? Convert.ToBase64String(File.ReadAllBytes(avatarCache)) : null;

foreach (var theme in new[] { Theme.Dark, Theme.Light })
{
    Write($"sky-{theme.Name}.svg", Sky(theme));
    Write($"terminal-{theme.Name}.svg", Terminal(theme));
    Write($"libreglot-{theme.Name}.svg", LibreglotCard(theme));
    Write($"week-{theme.Name}.svg", WeekCard(theme));
    Write($"stack-{theme.Name}.svg", Stack(theme));
    foreach (var tile in Tiles)
        Write($"tile-{tile.Key}-{theme.Name}.svg", Tile(theme, tile));
}
Console.WriteLine("done");

// ---------------------------------------------------------------- data

async Task Collect(string key, Func<Task<JsonNode>> fetch)
{
    try { data[key] = await fetch(); Console.WriteLine($"ok: {key}"); }
    catch (Exception e) { Console.Error.WriteLine($"warn: {key} kept from last run ({e.Message})"); }
}

async Task<JsonNode> Api(string path)
{
    using var res = await http.GetAsync($"https://api.github.com/{path}");
    res.EnsureSuccessStatusCode();
    return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
}

async Task<JsonNode?> Raw(string path)
{
    using var res = await http.GetAsync($"https://raw.githubusercontent.com/{MainRepo}/HEAD/{path}");
    if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
    res.EnsureSuccessStatusCode();
    return JsonNode.Parse(await res.Content.ReadAsStringAsync());
}

async Task<JsonNode> FetchLibreglot()
{
    var repo = await Api($"repos/{MainRepo}");

    using var commitsRes = await http.GetAsync($"https://api.github.com/repos/{MainRepo}/commits?per_page=1");
    commitsRes.EnsureSuccessStatusCode();
    var latest = JsonNode.Parse(await commitsRes.Content.ReadAsStringAsync())!.AsArray()[0]!;
    var commitCount = 1;
    if (commitsRes.Headers.TryGetValues("Link", out var links))
    {
        var last = links.SelectMany(l => l.Split(',')).FirstOrDefault(l => l.Contains("rel=\"last\""));
        var page = last is null ? null : System.Text.RegularExpressions.Regex.Match(last, @"[?&]page=(\d+)").Groups[1].Value;
        if (int.TryParse(page, out var n)) commitCount = n;
    }

    var courses = new JsonArray();
    foreach (var dir in (await Api($"repos/{MainRepo}/contents/{CoursesPath}")).AsArray())
    {
        if ((string?)dir!["type"] != "dir") continue;
        var name = (string)dir["name"]!;
        var course = await Raw($"{CoursesPath}/{name}/course.json");
        if (course is null) continue;
        async Task<int> Count(string file) => (await Raw($"{CoursesPath}/{name}/{file}"))?.AsArray().Count ?? 0;
        courses.Add((JsonNode)new JsonObject
        {
            ["code"] = (string?)course["target"]?["code"] ?? name,
            ["name"] = (string?)course["target"]?["name"] ?? name,
            ["native"] = (string?)course["native"]?["name"] ?? "",
            ["title"] = (string?)course["title"] ?? "",
            ["greeting"] = (string?)course["greeting"] ?? "",
            ["description"] = (string?)course["description"] ?? "",
            ["lessons"] = await Count("lessons.json"),
            ["dictation"] = await Count("dictation.json"),
            ["words"] = await Count("vocabulary.json"),
            ["sentences"] = await Count("sentences.json"),
        });
    }

    return new JsonObject
    {
        ["stars"] = (int)repo["stargazers_count"]!,
        ["commits"] = commitCount,
        ["lastCommit"] = new JsonObject
        {
            ["message"] = ((string)latest["commit"]!["message"]!).Split('\n')[0].Trim(),
            ["date"] = (string)latest["commit"]!["author"]!["date"]!,
        },
        ["languages"] = (await Api($"repos/{MainRepo}/languages")).DeepClone(),
        ["courses"] = courses,
    };
}

async Task<JsonNode> FetchActivity()
{
    var since = today.AddDays(-29);
    var days = new SortedDictionary<string, int>();
    var repos7 = new Dictionary<string, int>();
    for (var page = 1; page <= 10; page++)
    {
        var q = Uri.EscapeDataString($"author:{User} author-date:>={since:yyyy-MM-dd}");
        var res = await Api($"search/commits?q={q}&sort=author-date&order=desc&per_page=100&page={page}");
        var items = res["items"]!.AsArray();
        foreach (var item in items)
        {
            var date = DateTimeOffset.Parse((string)item!["commit"]!["author"]!["date"]!, CultureInfo.InvariantCulture);
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(date, tz).DateTime);
            var repo = (string)item["repository"]!["name"]!;
            if (repo == User) continue;
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            days[key] = days.GetValueOrDefault(key) + 1;
            if (day > today.AddDays(-7))
                repos7[repo] = repos7.GetValueOrDefault(repo) + 1;
        }
        if (items.Count < 100) break;
    }

    var daysJson = new JsonObject();
    foreach (var (k, v) in days) daysJson[k] = v;
    var reposJson = new JsonObject();
    foreach (var (k, v) in repos7.OrderByDescending(r => r.Value)) reposJson[k] = v;
    return new JsonObject
    {
        ["today"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["days"] = daysJson,
        ["repos7"] = reposJson,
    };
}

async Task<JsonNode> FetchRepos()
{
    var result = new JsonObject();
    foreach (var r in (await Api($"users/{User}/repos?per_page=100")).AsArray())
        result[(string)r!["name"]!] = new JsonObject
        {
            ["language"] = (string?)r["language"],
            ["pushed"] = (string?)r["pushed_at"],
        };
    return result;
}

// ---------------------------------------------------------------- terminal

string Terminal(Theme t)
{
    const int w = 880, size = 15, lh = 26, padX = 30;
    const double cw = size * 0.6;
    var lines = new List<string>
    {
        "",
        $"<tspan class='m'>  Determining projects to restore...</tspan>",
        $"<tspan class='m'>  Cristopher </tspan><tspan class='g' font-weight='700'>succeeded</tspan><tspan class='m'> (0 warnings, 0 errors)</tspan>",
        "",
        Row("name", "Cristopher Freeman", bold: true),
        Row("role", ".NET full-stack developer"),
        Row("stack", "C# · Blazor · .NET MAUI · ASP.NET Core"),
        Row("building", "Libreglot, free knowledge for every language"),
        Row("focus", "clean architecture, offline-first, open source"),
        Row("contact", "freemanc.dev@gmail.com"),
        "",
    };
    static string Row(string key, string value, bool bold = false) =>
        $"<tspan class='a'>  {key.PadRight(10)}</tspan><tspan class='t'{(bold ? " font-weight='700'" : "")}>{E(value)}</tspan>";

    const string prompt = "cristopher@dev:~$ ";
    const string command = "dotnet run --project Cristopher";
    var top = 40 + 34;
    var h = top + lines.Count * lh + 4;
    var promptSvg = "<tspan class='g'>cristopher@dev</tspan><tspan class='m'>:</tspan><tspan class='a'>~</tspan><tspan class='m'>$ </tspan>";
    var cmdX = padX + prompt.Length * cw;
    var cmdW = command.Length * cw;
    var typeEnd = 0.5 + 1.3;

    var body = new StringBuilder();
    body.Append(Card(w, h, t));
    body.Append($"<rect x='1' y='1' width='{w - 2}' height='40' rx='13' class='bar'/><rect x='1' y='28' width='{w - 2}' height='13' class='bar'/>");
    body.Append($"<line x1='1' y1='41' x2='{w - 1}' y2='41' stroke='{t.Border}'/>");
    foreach (var (c, i) in new[] { "#ff5f57", "#febc2e", "#28c840" }.Select((c, i) => (c, i)))
        body.Append($"<circle cx='{22 + i * 20}' cy='21' r='6' fill='{c}'/>");
    body.Append($"<text x='{w / 2}' y='26' text-anchor='middle' class='mono m' font-size='13'>cristopher@dev: ~/profile</text>");

    body.Append($"<text x='{padX}' y='{top}' class='mono t' font-size='{size}' xml:space='preserve'>{promptSvg}{E(command)}</text>");
    body.Append($"<rect class='cover' x='{F(cmdX)}' y='{top - 18}' width='{F(cmdW + 12)}' height='24' fill='{t.Card}' style='animation:type 1.3s steps({command.Length}) .5s both'/>");
    body.Append($"<style>@keyframes type{{from{{transform:translateX(0)}}to{{transform:translateX({F(cmdW + 1)}px)}}}}</style>");

    for (var i = 1; i < lines.Count; i++)
    {
        if (lines[i] == "") continue;
        var delay = typeEnd + 0.25 + i * 0.12;
        body.Append($"<text x='{padX}' y='{top + i * lh}' class='mono ln' font-size='{size}' xml:space='preserve' style='animation-delay:{F(delay)}s'>{lines[i]}</text>");
    }
    var lastY = top + lines.Count * lh;
    var cursorDelay = typeEnd + 0.4 + lines.Count * 0.12;
    body.Append($"<text x='{padX}' y='{lastY - lh + lh}' class='mono ln' font-size='{size}' xml:space='preserve' style='animation-delay:{F(cursorDelay)}s'>{promptSvg}</text>");
    body.Append($"<rect x='{F(cmdX)}' y='{lastY - 15}' width='9' height='19' class='cur' style='animation-delay:{F(cursorDelay)}s,{F(cursorDelay)}s'/>");

    if (avatar is not null)
    {
        const int r = 84;
        var cx = w - padX - r - 16;
        var cy = 42 + (h - 42) / 2;
        body.Append($"""
            <defs>
              <clipPath id='av'><circle cx='{cx}' cy='{cy}' r='{r}'/></clipPath>
              <linearGradient id='ring' x1='0' y1='0' x2='1' y2='1'><stop offset='0' stop-color='{t.Accent}'/><stop offset='1' stop-color='{t.Accent2}'/></linearGradient>
            </defs>
            <circle cx='{cx}' cy='{cy}' r='{r + 9}' fill='none' stroke='url(#ring)' stroke-width='3' stroke-dasharray='8 10' class='spin'/>
            <image href='data:image/jpeg;base64,{avatar}' x='{cx - r}' y='{cy - r}' width='{r * 2}' height='{r * 2}' clip-path='url(#av)' preserveAspectRatio='xMidYMid slice'/>
            <circle cx='{cx}' cy='{cy}' r='{r}' fill='none' stroke='{t.Border}' stroke-width='2'/>
            """);
    }

    var css = $$$"""
        .bar{fill:{{{t.Bar}}}}
        .ln{animation:show .01s both}
        .cur{fill:{{{t.Accent}}};animation:show .01s both,blink 1.1s steps(1) infinite}
        .spin{transform-origin:{{{w - padX - 84 - 16}}}px {{{42 + (h - 42) / 2}}}px;animation:spin 40s linear infinite}
        @keyframes show{from{opacity:0}to{opacity:1}}
        @keyframes blink{50%{opacity:0}}
        @keyframes spin{to{transform:rotate(360deg)}}
        @media (prefers-reduced-motion:reduce){.cover{display:none}}
        """;
    return Svg(w, h, t, "Terminal: dotnet run --project Cristopher prints who Cristopher Freeman is", css, body.ToString());
}

// ---------------------------------------------------------------- sky header (stars at night, clouds by day)

string Sky(Theme t)
{
    const int w = 880, h = 240;
    var rng = new Random(8);
    var body = new StringBuilder();
    body.Append($"""
        <defs>
          <clipPath id='frame'><rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14'/></clipPath>
          <radialGradient id='sky' cx='.5' cy='{(t.IsDark ? "1" : "0")}' r='1.1'>
            <stop offset='0' stop-color='{(t.IsDark ? "#1b2735" : "#d6e8f5")}'/>
            <stop offset='1' stop-color='{(t.IsDark ? "#090a0f" : "#ffffff")}'/>
          </radialGradient>
          <radialGradient id='halo'>
            <stop offset='0' stop-color='{(t.IsDark ? "#c4b5fd" : "#ffd36b")}' stop-opacity='{(t.IsDark ? ".35" : ".55")}'/>
            <stop offset='1' stop-color='{(t.IsDark ? "#c4b5fd" : "#ffd36b")}' stop-opacity='0'/>
          </radialGradient>
        </defs>
        <g clip-path='url(#frame)'>
        <rect width='{w}' height='{h}' fill='url(#sky)'/>
        """);

    if (t.IsDark)
    {
        // Three layers of stars rising at different speeds; each layer is drawn twice, one tile apart, so the loop never breaks.
        foreach (var (count, r, dur, opacity) in new[] { (150, 0.6, 14, 0.7), (55, 1.0, 28, 0.85), (22, 1.5, 42, 1.0) })
        {
            var tile = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var twinkle = rng.NextDouble() < 0.18;
                tile.Append($"<circle cx='{F(rng.NextDouble() * w)}' cy='{F(rng.NextDouble() * h)}' r='{F(r)}'");
                if (twinkle) tile.Append($" class='tw' style='animation-duration:{F(2 + rng.NextDouble() * 3)}s;animation-delay:-{F(rng.NextDouble() * 4)}s'");
                tile.Append("/>");
            }
            body.Append($"<g fill='#fff' opacity='{F(opacity)}' class='rise' style='animation-duration:{dur}s'>{tile}<g transform='translate(0 {h})'>{tile}</g></g>");
        }
        body.Append($"<circle cx='{w - 110}' cy='70' r='70' fill='url(#halo)'/>");
        body.Append($"<circle cx='{w - 110}' cy='70' r='26' fill='#f4f1ff'/>");
        body.Append($"<circle cx='{w - 118}' cy='62' r='5' fill='#ddd6fe'/><circle cx='{w - 101}' cy='80' r='3.5' fill='#ddd6fe'/><circle cx='{w - 98}' cy='60' r='2.5' fill='#ddd6fe'/>");
    }
    else
    {
        body.Append($"<circle cx='{w - 110}' cy='70' r='80' fill='url(#halo)'/>");
        body.Append($"<circle cx='{w - 110}' cy='70' r='28' fill='#ffc93c' class='sun'/>");
        // Flat clouds like the VFC theme switch: far ones small, pale and slow, near ones big and fast.
        foreach (var (count, scale, dur, front, back, opacity) in new[]
        {
            (5, 0.55, 140, "#c9ddeb", "#b7cfe0", 0.6),
            (4, 0.9, 100, "#e2eef6", "#bcd5e6", 0.9),
            (3, 1.4, 65, "#f3fdff", "#aacadf", 1.0),
        })
            for (var i = 0; i < count; i++)
            {
                var y = 30 + rng.NextDouble() * (h - 60);
                var delay = -(dur * (i + rng.NextDouble() * 0.6) / count);
                body.Append($"<g class='drift' style='animation-duration:{dur}s;animation-delay:{F(delay)}s' opacity='{F(opacity)}'><g transform='translate(0 {F(y)}) scale({F(scale)})'>");
                body.Append($"<circle cx='12' cy='-14' r='13' fill='{back}'/><circle cx='42' cy='-12' r='19' fill='{back}'/><circle cx='72' cy='-2' r='12' fill='{back}'/>");
                body.Append($"<circle cx='16' cy='0' r='16' fill='{front}'/><circle cx='34' cy='-8' r='18' fill='{front}'/><circle cx='58' cy='-2' r='14' fill='{front}'/>");
                body.Append($"<rect x='0' y='-2' width='84' height='18' rx='9' fill='{front}'/></g></g>");
            }
    }

    var ink = t.IsDark ? "#ffffff" : "#1f2328";
    var sub = t.IsDark ? "#c9d1d9" : "#3d4651";
    body.Append($"<text x='48' y='{h / 2 - 8}' font-size='46' font-weight='800' letter-spacing='-1.2' fill='{ink}' class='up'>Cristopher Freeman</text>");
    body.Append($"<text x='50' y='{h / 2 + 28}' font-size='18' font-weight='600' fill='{sub}' class='up' style='animation-delay:.2s'>.NET full-stack developer · building <tspan fill='{t.Accent}'>Libreglot</tspan></text>");
    body.Append($"<text x='51' y='{h / 2 + 62}' class='mono up' font-size='13' fill='{sub}' style='animation-delay:.4s'>C# · Blazor · .NET MAUI · ASP.NET Core</text>");
    body.Append("</g>");
    body.Append($"<rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14' fill='none' stroke='{t.Border}'/>");

    var css = $$$"""
        .rise{animation:rise linear infinite}
        .tw{animation:tw ease-in-out infinite alternate}
        .drift{animation:drift linear infinite}
        .sun{transform-origin:{{{w - 110}}}px 70px;animation:pulse 6s ease-in-out infinite alternate}
        .up{animation:up .7s ease-out both}
        @keyframes rise{to{transform:translateY(-{{{h}}}px)}}
        @keyframes tw{from{opacity:1}to{opacity:.15}}
        @keyframes drift{from{transform:translateX(-140px)}to{transform:translateX({{{w + 20}}}px)}}
        @keyframes pulse{to{transform:scale(1.06)}}
        @keyframes up{from{opacity:0;transform:translateY(8px)}to{opacity:1;transform:none}}
        """;
    return Svg(w, h, t, "Cristopher Freeman, .NET full-stack developer building Libreglot, over an animated sky", css, body.ToString());
}

// ---------------------------------------------------------------- libreglot
// ---------------------------------------------------------------- libreglot (its home screen, dracula theme)

string LibreglotCard(Theme t)
{
    // daisyUI "dracula" as Libreglot ships it. Same art in both GitHub themes: it's a picture of the app.
    const string page = "#22232c", panel = "#2a2b36", neutral = "#414558", ink = "#f8f8f2", dim = "#a9abb8",
        pink = "#ff79c6", pinkInk = "#2b0d1f", orange = "#ffb86c";
    const int w = 880, h = 430, side = 200, bar = 32, foot = 44;
    var lg = data["libreglot"];
    var courses = lg?["courses"]?.AsArray().Select(c => c!).ToList() ?? [];
    int Sum(string k) => courses.Sum(c => (int?)c[k] ?? 0);
    string S(JsonNode c, string k, string fallback = "") => (string?)c[k] is { Length: > 0 } v ? v : fallback;
    var streak = Streak();

    var body = new StringBuilder();
    body.Append($"<defs><clipPath id='win'><rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14'/></clipPath>");
    body.Append("<linearGradient id='shine' x1='0' x2='1'><stop offset='0' stop-color='#fff' stop-opacity='0'/><stop offset='.5' stop-color='#fff' stop-opacity='.45'/><stop offset='1' stop-color='#fff' stop-opacity='0'/></linearGradient></defs>");
    body.Append($"<g clip-path='url(#win)'><rect width='{w}' height='{h}' fill='{page}'/>");

    // title bar
    body.Append($"<rect width='{w}' height='{bar}' fill='{panel}'/>");
    body.Append(Icon(Hero.Language, 12, 9, 14, pink, 2));
    body.Append($"<text x='31' y='21' font-size='12' font-weight='600' fill='{ink}'>Libre<tspan fill='{pink}'>glot</tspan></text>");
    body.Append($"<path d='M{w - 132} 16h10M{w - 81} 11h10v10h-10zM{w - 30} 11l10 10m0-10l-10 10' stroke='{dim}' stroke-width='1.2' fill='none'/>");

    // sidebar
    body.Append($"<rect y='{bar}' width='{side}' height='{h - bar - foot}' fill='{panel}'/>");
    body.Append(Icon(Hero.Language, 18, bar + 20, 22, pink, 1.8));
    body.Append($"<text x='46' y='{bar + 38}' class='gr' font-size='21' fill='{ink}'>Libre<tspan fill='{pink}'>glot</tspan></text>");
    body.Append(Icon(Hero.Fire, side - 46, bar + 23, 17, orange, 1.8));
    body.Append($"<text x='{side - 24}' y='{bar + 37}' class='gr' font-size='14' fill='{orange}'>{streak}</text>");
    body.Append($"<text x='18' y='{bar + 60}' font-size='11' fill='{dim}'>Conocimiento libre para todos</text><text x='18' y='{bar + 75}' font-size='11' fill='{dim}'>los idiomas</text>");
    var selY = bar + 90;
    body.Append($"<rect x='12.5' y='{selY + .5}' width='{side - 25}' height='32' rx='8' fill='none' stroke='{neutral}'/>");
    body.Append(Icon(Hero.AcademicCap, 22, selY + 8, 16, dim, 1.5));
    body.Append($"<line x1='46' y1='{selY + 7}' x2='46' y2='{selY + 25}' stroke='{neutral}'/>");
    body.Append(Icon(Hero.ChevronDown, side - 36, selY + 11, 11, ink, 3));
    var menu = new (string Icon, string Label)[]
    {
        (Hero.Home, "Inicio"), (Hero.BookOpen, "Lecciones"), (Hero.Photo, "Palabras nuevas"), (Hero.SpeakerWave, "Dictado"),
        (Hero.Microphone, "Pronunciación"), (Hero.MusicalNote, "Canciones"), (Hero.PuzzlePiece, "Minijuegos"),
    };
    for (var i = 0; i < menu.Length; i++)
    {
        var my = selY + 46 + i * 28;
        if (i == 0) body.Append($"<rect x='12' y='{my}' width='{side - 24}' height='24' rx='6' fill='{neutral}'/>");
        body.Append(Icon(menu[i].Icon, 20, my + 4, 16, ink, 1.5));
        body.Append($"<text x='44' y='{my + 16}' font-size='12' fill='{ink}'>{E(menu[i].Label)}</text>");
    }

    // top-right controls
    body.Append(Icon(Hero.SpeakerWave, w - 92, bar + 15, 16, ink, 1.5));
    body.Append($"<rect x='{w - 66}' y='{bar + 11}' width='42' height='24' rx='12' fill='#1e1f27' stroke='{neutral}'/><circle cx='{w - 36}' cy='{bar + 23}' r='9' fill='#c9cbd6'/><circle cx='{w - 39}' cy='{bar + 20}' r='2' fill='#9a9cab'/><circle cx='{w - 33}' cy='{bar + 26}' r='1.6' fill='#9a9cab'/>");

    // hero
    const int hx = side + 22, hy = bar + 46, hw = w - side - 44, hh = 262;
    body.Append($"<rect x='{hx}' y='{hy}' width='{hw}' height='{hh}' rx='16' fill='{panel}'/>");
    var art = Art("woman-earth-hugging", new()
    {
        ["--ill-mid"] = "#9e5685", ["--ill-soft"] = "#694161", ["--ill-faint"] = "#48364c",
        ["--ill-paper"] = "#282a36", ["--ill-ink"] = "#7a5240", ["--ill-strong"] = "#803862",
    });
    if (art is not null)
        body.Append($"<g class='float'><svg x='{hx + hw - 218}' y='{hy + 26}' width='200' height='210' {art}</g>");

    var shown = courses.Count > 0 ? courses : [new JsonObject { ["name"] = "Inglés", ["native"] = "Español", ["title"] = "Inglés para hispanohablantes", ["greeting"] = "Let's practice English!", ["description"] = "Escucha diálogos al estilo de las series, aprende gramática y diviértete con minijuegos." }];
    const int tx = hx + 32, textW = 370;
    for (var i = 0; i < shown.Count; i++)
    {
        var c = shown[i];
        var cls = shown.Count > 1 ? $" class='cyc' style='animation-delay:{i * 5}s'" : "";
        body.Append($"<g{cls}{(i > 0 ? " opacity='0'" : "")}>");
        body.Append($"<text x='58' y='{selY + 21}' font-size='12' font-weight='600' fill='{ink}'>{E(S(c, "name"))} · {E(S(c, "native", "Español"))}</text>");
        var title = S(c, "title");
        var bw = title.Length * 6.7 + 40;
        body.Append($"<rect x='{tx}' y='{hy + 30}' width='{F(bw)}' height='24' rx='12' fill='{pink}' fill-opacity='.14'/>");
        body.Append(Icon(Hero.AcademicCap, tx + 10, hy + 35, 14, pink, 1.6));
        body.Append($"<text x='{tx + 30}' y='{hy + 46}' font-size='12' fill='{pink}'>{E(title)}</text>");
        var greeting = S(c, "greeting").Replace('\'', '’');
        var gs = Math.Min(34, textW / (Math.Max(1, greeting.Length) * 0.57));
        body.Append($"<text x='{tx}' y='{hy + 100}' class='gr' font-size='{F(gs)}' fill='{ink}'>{E(greeting)}</text>");
        var dy = hy + 132;
        foreach (var line in Wrap(S(c, "description"), 50).Take(3))
        {
            body.Append($"<text x='{tx}' y='{dy}' font-size='14' fill='{ink}' fill-opacity='.8'>{E(line)}</text>");
            dy += 21;
        }
        body.Append("</g>");
    }
    var by = hy + 194;
    body.Append($"<clipPath id='btn'><rect x='{tx}' y='{by}' width='182' height='44' rx='9'/></clipPath>");
    body.Append($"<rect x='{tx}' y='{by}' width='182' height='44' rx='9' fill='{pink}'/>");
    body.Append(Icon(Hero.RocketLaunch, tx + 18, by + 13, 18, pinkInk, 1.8));
    body.Append($"<text x='{tx + 46}' y='{by + 28}' font-size='15.5' font-weight='800' fill='{pinkInk}'>Empezar dictado</text>");
    body.Append($"<g clip-path='url(#btn)'><rect x='{tx - 80}' y='{by}' width='60' height='44' fill='url(#shine)' transform='skewX(-20)' class='shine'/></g>");

    // footer with live numbers
    var fy = h - foot;
    body.Append($"<rect y='{fy}' width='{w}' height='{foot}' fill='#1b1c24'/><line x1='0' y1='{fy}' x2='{w}' y2='{fy}' stroke='{neutral}'/>");
    var stats = $"{N(Sum("lessons"))} lessons · {N(Sum("dictation"))} dictation phrases · {N(Sum("words"))} words · {courses.Count} courses · {N((int?)lg?["commits"] ?? 0)} commits";
    body.Append($"<text x='22' y='{fy + 27}' class='mono' font-size='12' fill='{dim}'><tspan fill='{pink}' font-weight='700'>FEATURED PROJECT</tspan>  {E(stats)}</text>");
    body.Append($"<text x='{w - 22}' y='{fy + 27}' text-anchor='end' class='mono' font-size='12' fill='{dim}'>AGPL-3.0</text>");
    body.Append("</g>");
    body.Append($"<rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14' fill='none' stroke='{t.Border}'/>");

    var n = Math.Max(1, shown.Count);
    var slice = 100.0 / n;
    var css = $$$"""
        .gr{font-family:'PGrotesk','PInter',sans-serif;font-weight:700}
        .cyc{animation:cyc {{{n * 5}}}s infinite both}
        @keyframes cyc{0%{opacity:0;transform:translateY(6px)}{{{F(slice * 0.08)}}}%{opacity:1;transform:none}{{{F(slice * 0.92)}}}%{opacity:1;transform:none}{{{F(slice)}}}%,100%{opacity:0;transform:translateY(-4px)}}
        .float{animation:float 4s ease-in-out infinite alternate}
        @keyframes float{to{transform:translateY(-7px)}}
        .shine{animation:shine 3.5s ease-in-out 1s infinite}
        @keyframes shine{0%{transform:skewX(-20deg) translateX(0)}40%,100%{transform:skewX(-20deg) translateX(320px)}}
        """;
    return Svg(w, h, t, $"Libreglot's home screen in the Dracula theme. {Sum("lessons")} lessons, {Sum("dictation")} dictation phrases, {Sum("words")} words, {courses.Count} courses", css, body.ToString());
}

int Streak()
{
    var days = data["activity"]?["days"]?.AsObject().ToDictionary(p => p.Key, p => (int)p.Value!) ?? [];
    var refDay = data["activity"]?["today"] is JsonNode d ? DateOnly.Parse((string)d!, CultureInfo.InvariantCulture) : today;
    int On(DateOnly day) => days.GetValueOrDefault(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    var streak = 0;
    for (var day = On(refDay) > 0 ? refDay : refDay.AddDays(-1); On(day) > 0; day = day.AddDays(-1)) streak++;
    return streak;
}

string? Art(string name, Dictionary<string, string> vars)
{
    var file = Path.Combine(scriptDir, "art", name + ".svg");
    if (!File.Exists(file)) return null;
    var svg = File.ReadAllText(file);
    foreach (var (k, v) in vars) svg = svg.Replace($"var({k})", v);
    var start = svg.IndexOf("viewBox", StringComparison.Ordinal);
    return svg[start..].Trim();
}

static string Icon(string d, double x, double y, double size, string color, double stroke) =>
    $"<path d='{d}' transform='translate({F(x)} {F(y)}) scale({F(size / 24)})' fill='none' stroke='{color}' stroke-width='{F(stroke)}' stroke-linecap='round' stroke-linejoin='round'/>";


// ---------------------------------------------------------------- week as a dictation round

string WeekCard(Theme t)
{
    const int w = 880, pad = 36;
    var act = data["activity"];
    var days = act?["days"]?.AsObject().ToDictionary(p => p.Key, p => (int)p.Value!) ?? [];
    var repos = act?["repos7"]?.AsObject().Select(p => (p.Key, (int)p.Value!)).ToList() ?? [];
    var refDay = act?["today"] is JsonNode d ? DateOnly.Parse((string)d!, CultureInfo.InvariantCulture) : today;
    int On(DateOnly day) => days.GetValueOrDefault(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    var week = Enumerable.Range(0, 7).Select(i => refDay.AddDays(i - 6)).ToList();
    var commits = week.Sum(On);
    var streak = 0;
    for (var day = On(refDay) > 0 ? refDay : refDay.AddDays(-1); On(day) > 0; day = day.AddDays(-1)) streak++;

    var sentence = commits == 0
        ? "This week I was planning the next big feature"
        : $"This week I pushed {commits} {(commits == 1 ? "commit" : "commits")} to {repos.Count} {(repos.Count == 1 ? "repo" : "repos")}"
          + (repos.Count > 0 ? $", mostly {repos[0].Key}" : "");
    var words = sentence.Split(' ');

    const int size = 19;
    const double cw = size * 0.6, chipH = 40, chipGap = 8;
    var rows = new List<List<(string Word, double X, double W)>> { new() };
    var x = (double)pad;
    foreach (var word in words)
    {
        var ww = word.Length * cw + 26;
        if (x + ww > w - pad) { rows.Add([]); x = pad; }
        rows[^1].Add((word, x, ww));
        x += ww + chipGap;
    }

    var chipsTop = 112.0;
    var resultY = chipsTop + rows.Count * (chipH + 10) + 34;
    var chartTop = resultY + 40;
    const double chartH = 70;
    var h = (int)(chartTop + chartH + 48);

    var body = new StringBuilder();
    body.Append(Card(w, h, t));
    body.Append($"<circle cx='{pad + 20}' cy='52' r='20' fill='{t.Accent2}'/>");
    body.Append($"<path d='M{pad + 12} 46h5l7-6v24l-7-6h-5z' fill='#fff'/><path d='M{pad + 28} 46a8 8 0 0 1 0 12' stroke='#fff' stroke-width='2.2' fill='none' stroke-linecap='round'/>");
    body.Append($"<text x='{pad + 54}' y='48' class='t' font-size='19' font-weight='700'>Dictation · My week on GitHub</text>");
    body.Append($"<text x='{pad + 54}' y='70' class='m' font-size='13.5'>Listen and type what you hear. Corrected word by word, like in Libreglot.</text>");
    body.Append($"<text x='{w - pad}' y='48' text-anchor='end' class='mono m' font-size='12'>{week[0].ToString("MMM d", CultureInfo.InvariantCulture)} – {week[^1].ToString("MMM d", CultureInfo.InvariantCulture)}</text>");

    var n = 0;
    foreach (var (row, ri) in rows.Select((r, i) => (r, i)))
    {
        var cy = chipsTop + ri * (chipH + 10);
        foreach (var (word, wx, ww) in row)
        {
            var isNum = word.Trim(',').All(char.IsDigit);
            body.Append($"<g class='pop' style='animation-delay:{F(0.3 + n++ * 0.11)}s'>");
            body.Append($"<rect x='{F(wx)}' y='{F(cy)}' width='{F(ww)}' height='{chipH}' rx='9' fill='{(isNum ? t.AccentSoft : t.Inset)}' stroke='{(isNum ? t.Accent : t.Border)}'/>");
            body.Append($"<rect x='{F(wx + 8)}' y='{F(cy + chipH - 5)}' width='{F(ww - 16)}' height='3' rx='1.5' fill='{t.Green}'/>");
            body.Append($"<text x='{F(wx + ww / 2)}' y='{F(cy + 26)}' text-anchor='middle' class='mono {(isNum ? "a" : "t")}' font-size='{size}' font-weight='{(isNum ? 700 : 400)}'>{E(word)}</text>");
            body.Append("</g>");
        }
    }

    var resultDelay = 0.4 + n * 0.11;
    var pills = new List<(string Text, string Fill, string Stroke, string Cls)>
    {
        ("100% correct", t.GreenSoft, t.Green, "g"),
        ($"+{commits * 10} XP", t.AccentSoft, t.Accent, "a"),
        ($"{streak}-day streak", t.YellowSoft, t.Yellow, "y"),
    };
    var px = (double)pad;
    body.Append($"<g class='pop' style='animation-delay:{F(resultDelay)}s'>");
    foreach (var (text, fill, stroke, cls) in pills)
    {
        var pw = text.Length * 7.8 + 40;
        body.Append($"<rect x='{F(px)}' y='{F(resultY - 20)}' width='{F(pw)}' height='30' rx='15' fill='{fill}' stroke='{stroke}'/>");
        var ix = px + 16;
        var iy = resultY - 5;
        body.Append(cls switch
        {
            "g" => $"<path d='M{F(ix - 5)} {F(iy)}l3.5 3.5 6.5-7' stroke='{stroke}' stroke-width='2.2' fill='none' stroke-linecap='round' stroke-linejoin='round'/>",
            "a" => $"<path d='M{F(ix)} {F(iy - 7)}l2 4.6 5 .5-3.8 3.3 1.1 4.9-4.3-2.6-4.3 2.6 1.1-4.9-3.8-3.3 5-.5z' fill='{stroke}'/>",
            _ => $"<path d='M{F(ix)} {F(iy - 8)}c4 4 5.5 6.5 5.5 9.5a5.5 5.5 0 0 1-11 0c0-2 1-3.5 2.3-4.6.2 1.8 1 2.8 2 3.2-.6-2.7.1-5.4 1.2-8.1z' fill='{stroke}'/>",
        });
        body.Append($"<text x='{F(px + 28)}' y='{F(resultY)}' class='{cls}' font-size='13.5' font-weight='700'>{E(text)}</text>");
        px += pw + 10;
    }
    body.Append("</g>");

    var max = Math.Max(1, week.Max(On));
    const double barW = 64;
    var slot = (w - pad * 2) / 7.0;
    for (var i = 0; i < 7; i++)
    {
        var c = On(week[i]);
        var bh = c == 0 ? 3 : Math.Max(8, chartH * c / max);
        var bx = pad + i * slot + (slot - barW) / 2;
        var by = chartTop + chartH - bh;
        var isToday = week[i] == refDay;
        body.Append($"<rect x='{F(bx)}' y='{F(by)}' width='{barW}' height='{F(bh)}' rx='6' fill='{(c == 0 ? t.Border : isToday ? t.Accent : t.Accent2)}' class='grow' style='animation-delay:{F(resultDelay + 0.1 + i * 0.06)}s'/>");
        if (c > 0) body.Append($"<text x='{F(bx + barW / 2)}' y='{F(by - 7)}' text-anchor='middle' class='mono t' font-size='12' font-weight='700'>{c}</text>");
        body.Append($"<text x='{F(bx + barW / 2)}' y='{F(chartTop + chartH + 22)}' text-anchor='middle' class='mono {(isToday ? "a" : "m")}' font-size='12'>{(isToday ? "today" : week[i].ToString("ddd", CultureInfo.InvariantCulture))}</text>");
    }

    var css = $$$"""
        .y{fill:{{{t.Yellow}}}}
        .pop{animation:pop .4s ease-out both}
        .grow{transform-box:fill-box;transform-origin:bottom;animation:grow .6s ease-out both}
        @keyframes pop{from{opacity:0;transform:translateY(8px)}to{opacity:1;transform:none}}
        @keyframes grow{from{transform:scaleY(0)}to{transform:scaleY(1)}}
        """;
    return Svg(w, h, t, $"My week on GitHub as a Libreglot dictation: {sentence}. {streak}-day streak.", css, body.ToString());
}

// ---------------------------------------------------------------- project tiles

string Tile(Theme t, TileInfo tile)
{
    const int w = 430, h = 190, pad = 26;
    var repo = data["repos"]?[tile.Repo];
    var body = new StringBuilder();
    body.Append(Card(w, h, t));
    body.Append($"<text x='{pad}' y='40' class='mono m' font-size='12'>~/{E(tile.Repo)}</text>");
    body.Append($"<text x='{pad}' y='72' class='t' font-size='22' font-weight='800' letter-spacing='-.4'>{E(tile.Title)}</text>");
    var y = 100;
    foreach (var line in Wrap(tile.Description, 50).Take(2))
    {
        body.Append($"<text x='{pad}' y='{y}' class='m' font-size='14'>{E(line)}</text>");
        y += 21;
    }
    var cx = (double)pad;
    foreach (var chip in tile.Tech)
        cx += Chip(body, t, cx, h - 50, chip, 11.5, false) + 6;
    if ((string?)repo?["pushed"] is string pushed)
    {
        var when = DateTimeOffset.Parse(pushed, CultureInfo.InvariantCulture).ToString("MMM yyyy", CultureInfo.InvariantCulture);
        body.Append($"<text x='{w - pad}' y='40' text-anchor='end' class='mono m' font-size='11.5'>updated {E(when)}</text>");
    }
    body.Append($"<path d='M{w - pad - 10} {h - 40}l6 -6m0 0h-5m5 0v5' stroke='{t.Muted}' stroke-width='1.6' fill='none' stroke-linecap='round' transform='translate(0 {-2})'/>");
    return Svg(w, h, t, $"{tile.Title}: {tile.Description}", "", body.ToString());
}

// ---------------------------------------------------------------- stack

string Stack(Theme t)
{
    const int w = 880, pad = 36, rowH = 46, labelW = 150;
    var groups = new (string Label, string[] Items)[]
    {
        ("Backend", ["C#", ".NET", "ASP.NET Core", "EF Core", "ASP.NET Identity"]),
        ("Frontend", ["Blazor", "Angular", "TypeScript", "Tailwind CSS", "daisyUI"]),
        ("Apps", [".NET MAUI", "Blazor Hybrid", "WebAssembly", "Android (Java)"]),
        ("Data", ["PostgreSQL", "SQLite", "IndexedDB"]),
        ("Also", ["Godot", "xUnit", "Git", "Docker", "Vercel"]),
    };
    var primary = new HashSet<string> { "C#", ".NET", "Blazor", ".NET MAUI" };
    var h = 30 + groups.Length * rowH + 14;

    var body = new StringBuilder();
    body.Append(Card(w, h, t));
    for (var i = 0; i < groups.Length; i++)
    {
        var y = 30 + i * rowH;
        if (i > 0) body.Append($"<line x1='{pad}' y1='{y - 6}' x2='{w - pad}' y2='{y - 6}' stroke='{t.Border}' stroke-dasharray='2 4'/>");
        body.Append($"<text x='{pad}' y='{y + 22}' class='mono m' font-size='12' font-weight='700' letter-spacing='1.5'>{E(groups[i].Label.ToUpperInvariant())}</text>");
        var x = (double)pad + labelW;
        foreach (var (item, j) in groups[i].Items.Select((s, j) => (s, j)))
        {
            body.Append($"<g class='pop' style='animation-delay:{F(0.1 + i * 0.12 + j * 0.05)}s'>");
            x += Chip(body, t, x, y + 4, item, 13, primary.Contains(item), tall: true) + 8;
            body.Append("</g>");
        }
    }
    var css = """
        .pop{animation:pop .4s ease-out both}
        @keyframes pop{from{opacity:0;transform:translateY(5px)}to{opacity:1;transform:none}}
        """;
    return Svg(w, h, t, "Tech stack: " + string.Join("; ", groups.Select(g => $"{g.Label}: {string.Join(", ", g.Items)}")), css, body.ToString());
}

// ---------------------------------------------------------------- helpers

string Svg(int w, int h, Theme t, string title, string css, string body)
{
    var used = new List<string>();
    var face = new StringBuilder();
    foreach (var (file, family, weight) in new[]
    {
        ("inter-400", "PInter", 400), ("inter-600", "PInter", 600), ("inter-800", "PInter", 800),
        ("jbmono-400", "PMono", 400), ("jbmono-700", "PMono", 700), ("grotesk-700", "PGrotesk", 700),
    })
    {
        if (!fonts.TryGetValue(file, out var b64)) continue;
        face.Append($"@font-face{{font-family:'{family}';font-weight:{weight};src:url(data:font/woff2;base64,{b64}) format('woff2')}}");
    }
    return $"""
        <svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="0 0 {w} {h}" role="img" aria-label="{E(title)}">
        <title>{E(title)}</title>
        <style>
        {face}
        text{"{"}font-family:'PInter',-apple-system,'Segoe UI',sans-serif{"}"}
        .mono{"{"}font-family:'PMono',ui-monospace,Consolas,monospace{"}"}
        .t{"{"}fill:{t.Text}{"}"} .m{"{"}fill:{t.Muted}{"}"} .a{"{"}fill:{t.Accent}{"}"} .g{"{"}fill:{t.Green}{"}"}
        {css}
        @media (prefers-reduced-motion:reduce){"{"}*{"{"}animation:none!important{"}"}{"}"}
        </style>
        {body}
        </svg>
        """;
}

string Card(int w, int h, Theme t) =>
    $"<rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14' fill='{t.Card}' stroke='{t.Border}'/>";

double Chip(StringBuilder sb, Theme t, double x, double y, string text, double size, bool strong, bool tall = false)
{
    var cw = size * 0.6;
    var ph = tall ? 30 : 24;
    var pw = text.Length * cw + (tall ? 24 : 18);
    sb.Append($"<rect x='{F(x)}' y='{F(y)}' width='{F(pw)}' height='{ph}' rx='{ph / 2}' fill='{(strong ? t.AccentSoft : t.Inset)}' stroke='{(strong ? t.Accent : t.Border)}'/>");
    sb.Append($"<text x='{F(x + pw / 2)}' y='{F(y + ph / 2 + size * 0.36)}' text-anchor='middle' class='mono {(strong ? "a" : "t")}' font-size='{F(size)}'{(strong ? " font-weight='700'" : "")}>{E(text)}</text>");
    return pw;
}

void Write(string name, string svg)
{
    File.WriteAllText(Path.Combine(assets, name), svg.ReplaceLineEndings("\n"));
}

static string E(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
static string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
static string N(int n) => n.ToString("#,0", CultureInfo.InvariantCulture);
static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

static List<string> Wrap(string text, int max)
{
    var lines = new List<string>();
    var line = new StringBuilder();
    foreach (var word in text.Split(' '))
    {
        if (line.Length > 0 && line.Length + 1 + word.Length > max) { lines.Add(line.ToString()); line.Clear(); }
        if (line.Length > 0) line.Append(' ');
        line.Append(word);
    }
    if (line.Length > 0) lines.Add(line.ToString());
    return lines;
}

string Ago(DateTimeOffset date)
{
    var span = now - date;
    if (span.TotalHours < 1) return "just now";
    if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
    if (span.TotalDays < 30) return $"{(int)span.TotalDays}d ago";
    return date.ToString("MMM d", CultureInfo.InvariantCulture);
}

static string LangColor(string lang) => lang switch
{
    "C#" => "#178600",
    "HTML" => "#e34c26",
    "JavaScript" => "#f1e05a",
    "CSS" => "#663399",
    "TypeScript" => "#3178c6",
    "Dockerfile" => "#384d54",
    "Inno Setup" => "#264b99",
    _ => "#8b949e",
};

static TimeZoneInfo FindTimeZone(string id)
{
    foreach (var candidate in new[] { id, "Central Standard Time (Mexico)" })
        if (TimeZoneInfo.TryFindSystemTimeZoneById(candidate, out var zone)) return zone;
    return TimeZoneInfo.Utc;
}

record Theme(string Name, bool IsDark, string Card, string Bar, string Inset, string Border, string Text, string Muted,
    string Accent, string Accent2, string AccentSoft, string Green, string GreenSoft, string Yellow, string YellowSoft)
{
    public static readonly Theme Dark = new("dark", true, "#0d1117", "#161b22", "#161b22", "#30363d", "#e6edf3", "#8b949e",
        "#a78bfa", "#7c3aed", "#a78bfa1f", "#3fb950", "#3fb9501f", "#e3b341", "#e3b3411f");
    public static readonly Theme Light = new("light", false, "#ffffff", "#f6f8fa", "#f6f8fa", "#d0d7de", "#1f2328", "#59636e",
        "#6d28d9", "#7c3aed", "#6d28d914", "#1a7f37", "#1a7f3714", "#9a6700", "#9a670014");
}

record TileInfo(string Key, string Repo, string Title, string Description, string[] Tech);

partial class Program
{
    static readonly TileInfo[] Tiles =
    [
        new("game", "Videogame_Project_University", "Roguelite arena shooter", "A Brotato-style roguelite built in Godot as a university project.", ["Godot", "GDScript"]),
        new("datingapp", "DatingApp", "DatingApp", "Full-stack app with an Angular SPA and an ASP.NET Core API.", ["Angular", "TypeScript", "ASP.NET Core"]),
        new("android", "10CAppMovilBase", "Android app", "Native Android mobile app written in Java.", ["Java", "Android"]),
        new("lovelab", "love-lab", "love-lab", "Small personal web projects, deployed on Vercel.", ["HTML", "CSS", "JavaScript"]),
    ];
}

static class Hero
{
    public const string Language = "m10.5 21 5.25-11.25L21 21m-9-3h7.5M3 5.621a48.474 48.474 0 0 1 6-.371m0 0c1.12 0 2.233.038 3.334.114M9 5.25V3m3.334 2.364C11.176 10.658 7.69 15.08 3 17.502m9.334-12.138c.896.061 1.785.147 2.666.257m-4.589 8.495a18.023 18.023 0 0 1-3.827-5.802";
    public const string AcademicCap = "M4.26 10.147a60.438 60.438 0 0 0-.491 6.347A48.62 48.62 0 0 1 12 20.904a48.62 48.62 0 0 1 8.232-4.41 60.46 60.46 0 0 0-.491-6.347m-15.482 0a50.636 50.636 0 0 0-2.658-.813A59.906 59.906 0 0 1 12 3.493a59.903 59.903 0 0 1 10.399 5.84c-.896.248-1.783.52-2.658.814m-15.482 0A50.717 50.717 0 0 1 12 13.489a50.702 50.702 0 0 1 7.74-3.342M6.75 15a.75.75 0 1 0 0-1.5.75.75 0 0 0 0 1.5Zm0 0v-3.675A55.378 55.378 0 0 1 12 8.443m-7.007 11.55A5.981 5.981 0 0 0 6.75 15.75v-1.5";
    public const string RocketLaunch = "M15.59 14.37a6 6 0 0 1-5.84 7.38v-4.8m5.84-2.58a14.98 14.98 0 0 0 6.16-12.12A14.98 14.98 0 0 0 9.631 8.41m5.96 5.960a14.926 14.926 0 0 1-5.841 2.58m-.119-8.54a6 6 0 0 0-7.381 5.84h4.8m2.581-5.84a14.927 14.927 0 0 0-2.58 5.84m2.699 2.7c-.103.021-.207.041-.311.06a15.09 15.09 0 0 1-2.448-2.448 14.9 14.9 0 0 1 .06-.312m-2.24 2.39a4.493 4.493 0 0 0-1.757 4.306 4.493 4.493 0 0 0 4.306-1.758M16.5 9a1.5 1.5 0 1 1-3 0 1.5 1.5 0 0 1 3 0Z";
    public const string Home = "m2.25 12 8.954-8.955c.44-.439 1.152-.439 1.591 0L21.75 12M4.5 9.75v10.125c0 .621.504 1.125 1.125 1.125H9.75v-4.875c0-.621.504-1.125 1.125-1.125h2.25c.621 0 1.125.504 1.125 1.125V21h4.125c.621 0 1.125-.504 1.125-1.125V9.75M8.25 21h8.25";
    public const string BookOpen = "M12 6.042A8.967 8.967 0 0 0 6 3.75c-1.052 0-2.062.18-3 .512v14.25A8.987 8.987 0 0 1 6 18c2.305 0 4.408.867 6 2.292m0-14.25a8.966 8.966 0 0 1 6-2.292c1.052 0 2.062.18 3 .512v14.25A8.987 8.987 0 0 0 18 18a8.967 8.967 0 0 0-6 2.292m0-14.25v14.25";
    public const string Photo = "m2.25 15.75 5.159-5.159a2.25 2.25 0 0 1 3.182 0l5.159 5.159m-1.5-1.5 1.409-1.409a2.25 2.25 0 0 1 3.182 0l2.909 2.909m-18 3.750h16.5a1.5 1.5 0 0 0 1.5-1.5V6a1.5 1.5 0 0 0-1.5-1.5H3.75A1.5 1.5 0 0 0 2.25 6v12a1.5 1.5 0 0 0 1.5 1.5Zm10.5-11.25h.008v.008h-.008V8.25Zm.375 0a.375.375 0 1 1-.75 0 .375.375 0 0 1 .75 0Z";
    public const string SpeakerWave = "M19.114 5.636a9 9 0 0 1 0 12.728M16.463 8.288a5.25 5.25 0 0 1 0 7.424M6.75 8.25l4.72-4.72a.75.75 0 0 1 1.28.53v15.88a.75.75 0 0 1-1.28.53l-4.72-4.72H4.51c-.88 0-1.704-.507-1.938-1.354A9.009 9.009 0 0 1 2.25 12c0-.83.112-1.633.322-2.396C2.806 8.756 3.63 8.25 4.51 8.25H6.75Z";
    public const string Microphone = "M12 18.75a6 6 0 0 0 6-6v-1.5m-6 7.5a6 6 0 0 1-6-6v-1.5m6 7.5v3.75m-3.75 0h7.5M12 15.75a3 3 0 0 1-3-3V4.5a3 3 0 1 1 6 0v8.25a3 3 0 0 1-3 3Z";
    public const string MusicalNote = "m9 9 10.5-3m0 6.553v3.75a2.25 2.25 0 0 1-1.632 2.163l-1.32.377a1.803 1.803 0 1 1-.99-3.467l2.31-.66a2.25 2.25 0 0 0 1.632-2.163Zm0 0V2.25L9 5.25v10.303m0 0v3.75a2.25 2.25 0 0 1-1.632 2.163l-1.32.377a1.803 1.803 0 0 1-.99-3.467l2.31-.66A2.25 2.25 0 0 0 9 15.553Z";
    public const string PuzzlePiece = "M14.25 6.087c0-.355.186-.676.401-.959.221-.29.349-.634.349-1.003 0-1.036-1.007-1.875-2.25-1.875s-2.25.84-2.25 1.875c0 .369.128.713.349 1.003.215.283.401.604.401.959v0a.64.64 0 0 1-.657.643 48.39 48.39 0 0 1-4.163-.3c.186 1.613.293 3.25.315 4.907a.656.656 0 0 1-.658.663v0c-.355 0-.676-.186-.959-.401a1.647 1.647 0 0 0-1.003-.349c-1.036 0-1.875 1.007-1.875 2.25s.84 2.25 1.875 2.25c.369 0 .713-.128 1.003-.349.283-.215.604-.401.959-.401v0c.31 0 .555.26.532.57a48.039 48.039 0 0 1-.642 5.056c1.518.19 3.058.309 4.616.354a.64.64 0 0 0 .657-.643v0c0-.355-.186-.676-.401-.959a1.647 1.647 0 0 1-.349-1.003c0-1.035 1.008-1.875 2.25-1.875 1.243 0 2.25.84 2.25 1.875 0 .369-.128.713-.349 1.003-.215.283-.4.604-.4.959v0c0 .333.277.599.61.58a48.1 48.1 0 0 0 5.427-.63 48.05 48.05 0 0 0 .582-4.717.532.532 0 0 0-.533-.57v0c-.355 0-.676.186-.959.401-.29.221-.634.349-1.003.349-1.035 0-1.875-1.007-1.875-2.25s.84-2.25 1.875-2.25c.37 0 .713.128 1.003.349.283.215.604.401.96.401v0a.656.656 0 0 0 .658-.663 48.422 48.422 0 0 0-.37-5.360c-1.886.342-3.81.574-5.766.689a.578.578 0 0 1-.61-.58v0Z";
    public const string Fire = "M15.362 5.214A8.252 8.252 0 0 1 12 21 8.25 8.25 0 0 1 6.038 7.047 8.287 8.287 0 0 0 9 9.601a8.983 8.983 0 0 1 3.361-6.867 8.21 8.21 0 0 0 3 2.48ZM12 18a3.75 3.75 0 0 0 .495-7.468 5.99 5.99 0 0 0-1.925 3.547 5.975 5.975 0 0 1-2.133-1.001A3.75 3.75 0 0 0 12 18Z";
    public const string ChevronDown = "m19.5 8.25-7.5 7.5-7.5-7.5";
}
