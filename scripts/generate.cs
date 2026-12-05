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
}

File.WriteAllText(dataFile, data.ToJsonString(new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
}) + "\n");

var fonts = new Dictionary<string, string>();
foreach (var f in Directory.GetFiles(fontsDir, "*.woff2"))
    fonts[Path.GetFileNameWithoutExtension(f)] = Convert.ToBase64String(File.ReadAllBytes(f));

// 96px copies of each app's own logo, recolored where the app uses it as a mask.
var logos = new Dictionary<string, string>();
foreach (var f in Directory.GetFiles(Path.Combine(scriptDir, "art"), "logo-*.png"))
    logos[Path.GetFileNameWithoutExtension(f)["logo-".Length..]] = Convert.ToBase64String(File.ReadAllBytes(f));

foreach (var theme in new[] { Theme.Dark, Theme.Light })
{
    Write($"sky-{theme.Name}.svg", Sky(theme));
    Write($"libreglot-{theme.Name}.svg", LibreglotCard(theme));
    Write($"week-{theme.Name}.svg", WeekCard(theme));
    foreach (var project in Projects)
        Write($"project-{project.Key}-{theme.Name}.svg", Project(theme, project));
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
    const int w = 880, size = 15, lh = 26, padX = 30;
    const double cw = size * 0.6;
    var act = data["activity"];
    var days = act?["days"]?.AsObject().ToDictionary(p => p.Key, p => (int)p.Value!) ?? [];
    var repos = act?["repos7"]?.AsObject().Select(p => (p.Key, (int)p.Value!)).ToList() ?? [];
    var refDay = act?["today"] is JsonNode d ? DateOnly.Parse((string)d!, CultureInfo.InvariantCulture) : today;
    int On(DateOnly day) => days.GetValueOrDefault(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    var week = Enumerable.Range(0, 7).Select(i => refDay.AddDays(i - 6)).ToList();
    var commits = week.Sum(On);
    var streak = Streak();
    var max = Math.Max(1, week.Max(On));

    const string command = "git log --author=ElDevFreeman --since=\"7 days ago\" --stat";
    var promptSvg = "<tspan class='g'>cristopher@dev</tspan><tspan class='m'>:</tspan><tspan class='a'>~</tspan><tspan class='m'>$ </tspan>";
    var cmdX = padX + "cristopher@dev:~$ ".Length * cw;
    var cmdW = command.Length * cw;
    const double typeStart = .5, typeDur = 1.6;

    // output lines; null = blank, "bar:i" = one day of the chart
    var lines = new List<string?> { null };
    lines.Add(commits == 0
        ? "<tspan class='m'>  nothing pushed this week, planning the next big feature</tspan>"
        : $"<tspan class='m'>  </tspan><tspan class='a' font-weight='700'>{commits}</tspan><tspan class='t'> {(commits == 1 ? "commit" : "commits")}</tspan><tspan class='m'> to </tspan><tspan class='a' font-weight='700'>{repos.Count}</tspan><tspan class='t'> {(repos.Count == 1 ? "repo" : "repos")}</tspan>"
          + (repos.Count > 0 ? $"<tspan class='m'>, mostly </tspan><tspan class='t' font-weight='700'>{E(repos[0].Key)}</tspan>" : ""));
    lines.Add(null);
    for (var i = 0; i < 7; i++) lines.Add($"bar:{i}");
    lines.Add(null);
    lines.Add($"<tspan class='g' font-weight='700'>  ✔ build succeeded</tspan><tspan class='m'>  ·  </tspan><tspan class='y' font-weight='700'>{streak}-day streak</tspan><tspan class='m'>  ·  {week[0].ToString("MMM d", CultureInfo.InvariantCulture)} – {week[^1].ToString("MMM d", CultureInfo.InvariantCulture)}</tspan>");
    lines.Add(null);

    var top = 40 + 34;
    var h = top + lines.Count * lh + 10;
    var body = new StringBuilder();
    body.Append(Card(w, h, t));
    body.Append($"<rect x='1' y='1' width='{w - 2}' height='40' rx='13' fill='{t.Bar}'/><rect x='1' y='28' width='{w - 2}' height='13' fill='{t.Bar}'/>");
    body.Append($"<line x1='1' y1='41' x2='{w - 1}' y2='41' stroke='{t.Border}'/>");
    foreach (var (c, i) in new[] { "#ff5f57", "#febc2e", "#28c840" }.Select((c, i) => (c, i)))
        body.Append($"<circle cx='{22 + i * 20}' cy='21' r='6' fill='{c}'/>");
    body.Append($"<text x='{w / 2}' y='26' text-anchor='middle' class='mono m' font-size='13'>cristopher@dev: ~/this-week</text>");

    body.Append($"<text x='{padX}' y='{top}' class='mono t' font-size='{size}' xml:space='preserve'>{promptSvg}{E(command)}</text>");
    body.Append($"<clipPath id='wk'><rect x='1' y='42' width='{w - 2}' height='{h - 43}'/></clipPath><g clip-path='url(#wk)'><rect x='{F(cmdX)}' y='{top - 18}' width='{F(cmdW + 12)}' height='24' fill='{t.Card}' style='animation:type {F(typeDur)}s steps({command.Length}) {F(typeStart)}s both'/></g>");
    body.Append($"<style>@keyframes type{{from{{transform:translateX(0)}}to{{transform:translateX({F(cmdW + 1)}px)}}}}</style>");

    var delay = typeStart + typeDur + .2;
    const double labelW = 7 * cw, barX = padX + 2 * cw + labelW + 14, barMax = 520;
    for (var i = 1; i < lines.Count; i++)
    {
        var y = top + i * lh;
        var line = lines[i];
        if (line is null) continue;
        delay += .1;
        if (!line.StartsWith("bar:", StringComparison.Ordinal))
        {
            body.Append($"<text x='{padX}' y='{y}' class='mono ln' font-size='{size}' xml:space='preserve' style='animation-delay:{F(delay)}s'>{line}</text>");
            continue;
        }
        var di = int.Parse(line[4..], CultureInfo.InvariantCulture);
        var c = On(week[di]);
        var isToday = week[di] == refDay;
        var label = isToday ? "today" : week[di].ToString("ddd", CultureInfo.InvariantCulture);
        body.Append($"<text x='{padX}' y='{y}' class='mono ln {(isToday ? "a" : "m")}' font-size='{size}' xml:space='preserve' style='animation-delay:{F(delay)}s'>  {label}</text>");
        var bw = c == 0 ? 4 : Math.Max(10, barMax * c / max);
        body.Append($"<rect x='{F(barX)}' y='{y - 13}' width='{F(bw)}' height='15' rx='3' fill='{(c == 0 ? t.Border : isToday ? t.Accent : t.Accent2)}' class='grow' style='animation-delay:{F(delay + .05)}s'/>");
        if (c > 0) body.Append($"<text x='{F(barX + bw + 10)}' y='{y}' class='mono ln t' font-size='{size}' font-weight='700' style='animation-delay:{F(delay + .4)}s'>{c}</text>");
    }
    var lastY = top + lines.Count * lh;
    delay += .3;
    body.Append($"<text x='{padX}' y='{lastY}' class='mono ln' font-size='{size}' xml:space='preserve' style='animation-delay:{F(delay)}s'>{promptSvg}</text>");
    body.Append($"<rect x='{F(cmdX)}' y='{lastY - 15}' width='9' height='19' fill='{t.Accent}' class='cur' style='animation-delay:{F(delay)}s,{F(delay)}s'/>");

    var css = $$$"""
        .y{fill:{{{t.Yellow}}}}
        .ln{animation:ln .25s ease-out both}
        @keyframes ln{from{opacity:0}to{opacity:1}}
        .grow{transform-box:fill-box;transform-origin:left;animation:grow .7s ease-out both}
        @keyframes grow{from{transform:scaleX(0)}to{transform:scaleX(1)}}
        .cur{animation:ln .01s both,blink 1s steps(2) infinite}
        @keyframes blink{50%{opacity:0}}
        """;
    var summary = commits == 0 ? "no commits this week" : $"{commits} commits to {repos.Count} repos" + (repos.Count > 0 ? $", mostly {repos[0].Key}" : "");
    return Svg(w, h, t, $"My week on GitHub as terminal output: {summary}. {streak}-day streak.", css, body.ToString());
}

// ---------------------------------------------------------------- project screens

// Each card is a picture of the app's own main screen, in its own colors, so it looks the same in both GitHub themes.
string Project(Theme t, ProjectInfo p)
{
    const int w = 880, h = 430, bar = 32, foot = 62;
    var b = new StringBuilder();
    b.Append($"<defs><clipPath id='win'><rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14'/></clipPath>");
    b.Append("<filter id='sh' x='-10%' y='-20%' width='120%' height='150%'><feDropShadow dx='0' dy='4' stdDeviation='6' flood-color='#0b1020' flood-opacity='.13'/></filter>");
    b.Append("<linearGradient id='shine' x1='0' x2='1'><stop offset='0' stop-color='#fff' stop-opacity='0'/><stop offset='.5' stop-color='#fff' stop-opacity='.4'/><stop offset='1' stop-color='#fff' stop-opacity='0'/></linearGradient></defs>");
    b.Append("<g clip-path='url(#win)'>");
    var look = p.Key switch
    {
        "rumbokit" => RumboKitScreen(b, bar, w, h - foot),
        "sparta" => SpartaScreen(b, bar, w, h - foot),
        "escool" => EsCoolScreen(b, bar, w, h - foot),
        _ => CccScreen(b, bar, w, h - foot),
    };

    b.Append(Rc(0, 0, w, bar, 0, look.Bar));
    b.Append(Logo(p.Key, 11, 8, 16));
    b.Append(Tx(34, 21, p.Title, 12, look.Ink, 600));
    b.Append($"<path d='M{w - 132} 16h10M{w - 81} 11h10v10h-10zM{w - 30} 11l10 10m0-10l-10 10' stroke='{look.Dim}' stroke-width='1.2' fill='none'/>");

    var fy = h - foot;
    b.Append(Rc(0, fy, w, foot, 0, look.Foot) + $"<line x1='0' y1='{fy}' x2='{w}' y2='{fy}' stroke='{look.Line}'/>");
    // Sized to stay readable when the card is shown as a half-width thumbnail.
    b.Append($"<text x='24' y='{fy + 40}' font-size='26' font-weight='800' fill='{look.Accent}'>{E(p.Title)}</text>");
    b.Append($"<text x='{w - 24}' y='{fy + 39}' text-anchor='end' class='mono' font-size='17' fill='{look.Dim}'>{E(string.Join(" · ", p.Tech.Take(3)))}</text>");
    b.Append("</g>");
    b.Append($"<rect x='.5' y='.5' width='{w - 1}' height='{h - 1}' rx='14' fill='none' stroke='{t.Border}'/>");

    const string css = """
        .gr{font-family:'PGrotesk','PInter',sans-serif;font-weight:700}
        .pop{animation:pop .6s ease-out both}
        @keyframes pop{from{opacity:0;transform:translateY(8px)}to{opacity:1;transform:none}}
        .pulse{animation:pulse 1.6s ease-in-out infinite}
        @keyframes pulse{50%{opacity:.3}}
        .float{animation:float 4s ease-in-out infinite alternate}
        @keyframes float{to{transform:translateY(-6px)}}
        .shine{animation:shine 3.5s ease-in-out 1s infinite}
        @keyframes shine{0%{transform:skewX(-20deg) translateX(0)}40%,100%{transform:skewX(-20deg) translateX(320px)}}
        .grow{transform-box:fill-box;transform-origin:left;animation:growx .9s ease-out both}
        @keyframes growx{from{transform:scaleX(0)}to{transform:scaleX(1)}}
        .draw{animation:draw 1.4s ease-out both}
        @keyframes draw{from{stroke-dasharray:0 999}}
        """;
    return Svg(w, h, t, p.Alt, css, b.ToString());
}

string Logo(string key, double x, double y, double size, string extra = "") =>
    logos.TryGetValue(key, out var b64)
        ? $"<image href='data:image/png;base64,{b64}' x='{F(x)}' y='{F(y)}' width='{F(size)}' height='{F(size)}'{(extra.Length > 0 ? " " + extra : "")}/>"
        : "";

static string Tx(double x, double y, string s, double size, string fill, int weight = 400, string extra = "") =>
    $"<text x='{F(x)}' y='{F(y)}' font-size='{F(size)}' fill='{fill}'{(weight != 400 ? $" font-weight='{weight}'" : "")}{(extra.Length > 0 ? " " + extra : "")}>{E(s)}</text>";

static string Rc(double x, double y, double w, double h, double rx, string fill, string extra = "") =>
    $"<rect x='{F(x)}' y='{F(y)}' width='{F(w)}' height='{F(h)}' rx='{F(rx)}' fill='{fill}'{(extra.Length > 0 ? " " + extra : "")}/>";

// Rough Inter advance width, good enough to size pills around their labels.
static double Wd(string s, double size) => s.Length * size * 0.56;

// RumboKit Viajes, daisyUI "winter": the public home with the Ruta Maya slide.
Look RumboKitScreen(StringBuilder b, int top, int w, int bottom)
{
    const string page = "#f2f7ff", ink = "#394e6a", primary = "#057aff", navy = "#021431", wa = "#25d366";
    b.Append(Rc(0, top, w, bottom - top, 0, page));
    // navbar
    var ny = top;
    b.Append(Rc(0, ny, w, 46, 0, "#ffffff") + $"<line x1='0' y1='{ny + 46}' x2='{w}' y2='{ny + 46}' stroke='#e3e9f4'/>");
    b.Append(Logo("rumbokit", 24, ny + 10, 26));
    b.Append(Tx(58, ny + 29, "RumboKit Viajes", 15, ink, 800));
    var nx = 420.0;
    foreach (var (ic, label) in new[] { (Hero.Map, "Próximos tours"), (Hero.Ticket, "Mis reservas"), (Hero.Swatch, "Demos") })
    {
        b.Append(Icon(ic, nx, ny + 15, 15, ink, 1.6));
        b.Append(Tx(nx + 20, ny + 27, label, 12, ink, 600));
        nx += 20 + Wd(label, 12) + 22;
    }
    b.Append(Rc(w - 118, ny + 10, 96, 26, 13, wa));
    b.Append(Icon(Hero.Chat, w - 108, ny + 15, 15, "#ffffff", 1.7));
    b.Append(Tx(w - 88, ny + 27, "WhatsApp", 12, "#ffffff", 700));

    // hero "photo": dusk over the jungle and a pyramid, then the same dark gradient the site lays over its photos
    var hy = ny + 46; const int hh = 214;
    b.Append($"<defs><linearGradient id='rkSky' x1='0' y1='0' x2='0' y2='1'><stop offset='0' stop-color='#0b3b6f'/><stop offset='.55' stop-color='#3f86b8'/><stop offset='1' stop-color='#f4b26a'/></linearGradient>");
    b.Append("<linearGradient id='rkFade' x1='0' y1='1' x2='0' y2='0'><stop offset='0' stop-color='#000' stop-opacity='.85'/><stop offset='.5' stop-color='#000' stop-opacity='.35'/><stop offset='1' stop-color='#000' stop-opacity='0'/></linearGradient></defs>");
    b.Append(Rc(0, hy, w, hh, 0, "url(#rkSky)"));
    b.Append($"<circle cx='690' cy='{hy + 118}' r='34' fill='#ffd79a' opacity='.85'/>");
    b.Append($"<g class='float'><path d='M540 {hy + hh}l58-30h14v-14h10v-12h10v-12h10v-12h40v12h10v12h10v12h10v14h14l58 30z' fill='#3a2a22' opacity='.92'/>");
    b.Append($"<rect x='655' y='{hy + 128}' width='30' height='16' fill='#2a1d17'/></g>");
    b.Append($"<path d='M0 {hy + hh - 26}c60-18 110-6 170-16s120-22 190-8 140 4 200-6 150 2 200-8 90 6 120 4v{60}H0z' fill='#123a2a'/>");
    b.Append(Rc(0, hy, w, hh, 0, "url(#rkFade)"));
    b.Append($"<g class='pop'>");
    b.Append(Rc(40, hy + 54, 138, 22, 11, primary));
    b.Append(Icon(Hero.Sparkles, 49, hy + 58, 14, "#ffffff", 1.6));
    b.Append(Tx(68, hy + 69, "Salida confirmada", 11.5, "#ffffff", 600));
    b.Append(Tx(40, hy + 110, "Ruta Maya: Chichén Itzá y Valladolid", 30, "#ffffff", 800, "letter-spacing='-.6'"));
    b.Append(Tx(40, hy + 135, "4 días · Cenotes, pueblos mágicos y zona arqueológica", 13.5, "#ffffff", 400, "fill-opacity='.85'"));
    b.Append(Rc(40, hy + 150, 142, 34, 17, primary));
    b.Append(Icon(Hero.Ticket, 54, hy + 159, 16, "#ffffff", 1.7));
    b.Append(Tx(76, hy + 172, "Reservar ahora", 13, "#ffffff", 700));
    b.Append(Rc(192, hy + 150, 150, 34, 17, "#ffffff", "fill-opacity='.18' stroke='#ffffff' stroke-opacity='.5'"));
    b.Append(Tx(208, hy + 172, "Ver todos los tours", 13, "#ffffff", 600));
    b.Append("</g>");
    for (var i = 0; i < 3; i++) b.Append($"<circle cx='{w / 2 - 12 + i * 12}' cy='{hy + hh - 14}' r='3.5' fill='#fff' fill-opacity='{(i == 0 ? 1 : .45)}'/>");

    // stats bar overlapping the hero
    var sy = hy + hh - 24;
    b.Append(Rc(40, sy, w - 80, 66, 16, "#ffffff", "filter='url(#sh)'"));
    var stats = new[] { (Hero.Banknotes, "Aparta desde", "$400", "Liquida antes de tu salida"), (Hero.CalendarDays, "Próximas salidas", "6", "Naturaleza · Cultura · Pueblos mágicos"), (Hero.Chat, "Atención", "24/7", "Por WhatsApp, todo el viaje") };
    for (var i = 0; i < stats.Length; i++)
    {
        var (ic, label, value, desc) = stats[i];
        var sx = 64 + i * 262;
        if (i > 0) b.Append($"<line x1='{sx - 20}' y1='{sy + 14}' x2='{sx - 20}' y2='{sy + 52}' stroke='#e3e9f4'/>");
        b.Append(Rc(sx, sy + 15, 36, 36, 10, primary, "fill-opacity='.1'"));
        b.Append(Icon(ic, sx + 8, sy + 23, 20, primary, 1.6));
        b.Append(Tx(sx + 48, sy + 26, label, 10.5, ink, 400, "fill-opacity='.7'"));
        b.Append(Tx(sx + 48, sy + 45, value, 18, ink, 800));
        b.Append(Tx(sx + 48 + Wd(value, 18) * 1.2 + 10, sy + 45, desc, 10, ink, 400, "fill-opacity='.6'"));
    }

    // first row of the catalog, cut off by the window like a real scroll
    var cy = sy + 80;
    b.Append(Tx(40, cy + 4, "CATÁLOGO", 10, primary, 700, "letter-spacing='1.5'"));
    b.Append(Tx(40, cy + 26, "Próximos tours", 18, ink, 800));
    var tours = new[] { ("Huasteca Potosina", "$4,290", "#2f8f6b"), ("Bacalar y Tulum", "$7,490", "#1f9fc4"), ("Guanajuato y San Miguel", "$2,990", "#d98b3a") };
    for (var i = 0; i < tours.Length; i++)
    {
        var tx = 300 + i * 184;
        b.Append(Rc(tx, cy - 8, 172, 60, 12, "#ffffff", "filter='url(#sh)'"));
        b.Append(Rc(tx + 8, cy, 44, 44, 8, tours[i].Item3));
        b.Append(Tx(tx + 60, cy + 17, tours[i].Item1, 11, ink, 700));
        b.Append(Tx(tx + 60, cy + 36, "Desde " + tours[i].Item2, 11, primary, 700));
    }
    _ = navy;
    return new("#e3e9f4", ink, "#6b7a90", "#021431", "#021431", "#7fb8ff");
}

// Sparta's public gym site: dark hero, red glow, helmet watermark and the members-app phone.
Look SpartaScreen(StringBuilder b, int top, int w, int bottom)
{
    const string dark = "#18212c", red = "#b3141c", red2 = "#d42a2f", gold = "#c8892b", light = "#f7f8fa";
    b.Append("<defs><radialGradient id='spGlow' cx='.85' cy='.1' r='.6'><stop offset='0' stop-color='#d42a2f' stop-opacity='.45'/><stop offset='1' stop-color='#d42a2f' stop-opacity='0'/></radialGradient>");
    b.Append("<linearGradient id='spTile' x1='0' y1='0' x2='1' y2='1'><stop offset='0' stop-color='#c8434a'/><stop offset='1' stop-color='#b3141c'/></linearGradient></defs>");
    b.Append(Rc(0, top, w, bottom - top, 0, dark));
    b.Append(Rc(0, top, w, bottom - top, 0, "url(#spGlow)"));
    // floor lines like a gym photo under the gradient
    for (var i = 0; i < 7; i++) b.Append($"<line x1='{430 + i * 70}' y1='{bottom}' x2='{620 + i * 30}' y2='{top + 120}' stroke='#ffffff' stroke-opacity='.035' stroke-width='2'/>");
    b.Append(Logo("sparta", 470, top + 70, 250, "opacity='.05' transform='rotate(-12 595 195)'"));

    // glass navbar
    b.Append(Rc(0, top, w, 48, 0, "#18212c", "fill-opacity='.88'") + $"<line x1='0' y1='{top + 48}' x2='{w}' y2='{top + 48}' stroke='#ffffff' stroke-opacity='.08'/>");
    b.Append(Rc(22, top + 10, 28, 28, 8, "url(#spTile)", "style='filter:drop-shadow(0 0 6px #d42a2f88)'"));
    b.Append(Logo("sparta", 26, top + 14, 20));
    b.Append(Tx(60, top + 31, "SPARTA DEMO", 17, light, 800, "font-style='italic' letter-spacing='.5'"));
    var nx = 222.0;
    foreach (var label in new[] { "Sucursales", "Planes", "Promociones", "App de socios", "Preguntas" })
    {
        b.Append(Tx(nx, top + 29, label, 11.5, light, 500, "fill-opacity='.8'"));
        nx += Wd(label, 11.5) * 1.05 + 18;
    }
    b.Append(Tx(w - 232, top + 29, "Ya soy socio", 12, light, 600));
    b.Append(Rc(w - 140, top + 11, 118, 26, 13, red));
    b.Append(Tx(w - 126, top + 28, "Quiero informes", 12, "#ffffff", 700));

    // hero copy
    var hx = 44; var hy = top + 48;
    b.Append("<g class='pop'>");
    b.Append(Rc(hx, hy + 32, 190, 24, 12, "#ffffff", "fill-opacity='.08' stroke='#ffffff' stroke-opacity='.15'"));
    b.Append($"<circle cx='{hx + 14}' cy='{hy + 44}' r='4' fill='#22c55e' class='pulse'/>");
    b.Append($"<text x='{hx + 26}' y='{hy + 48}' font-size='11.5' fill='{light}'>Entrena en <tspan fill='{gold}' font-weight='700'>Sucursal Centro</tspan></text>");
    b.Append(Tx(hx, hy + 108, "ENTRENA COMO", 50, light, 800, "font-style='italic' letter-spacing='-1'"));
    b.Append(Tx(hx, hy + 156, "ESPARTANO", 50, red2, 800, "font-style='italic' letter-spacing='-1'"));
    b.Append(Tx(hx, hy + 186, "Peso libre, máquinas y rutinas hechas para tu sucursal.", 13.5, light, 400, "fill-opacity='.75'"));
    b.Append(Tx(hx, hy + 205, "Entras con tu celular.", 13.5, light, 400, "fill-opacity='.75'"));
    b.Append($"<clipPath id='spBtn'><rect x='{hx}' y='{hy + 222}' width='160' height='40' rx='20'/></clipPath>");
    b.Append(Rc(hx, hy + 222, 160, 40, 20, red));
    b.Append(Tx(hx + 22, hy + 247, "Quiero informes  →", 13.5, "#ffffff", 700));
    b.Append($"<g clip-path='url(#spBtn)'><rect x='{hx - 80}' y='{hy + 222}' width='60' height='40' fill='url(#shine)' class='shine'/></g>");
    b.Append(Rc(hx + 172, hy + 222, 196, 40, 20, "none", "stroke='#ffffff' stroke-opacity='.35'"));
    b.Append(Icon(Hero.MapPin, hx + 188, hy + 233, 17, light, 1.6));
    b.Append(Tx(hx + 212, hy + 247, "Encuentra tu sucursal", 13.5, light, 600));
    b.Append("</g>");

    // stats strip at the bottom
    var sy = bottom - 50;
    b.Append(Rc(0, sy, w, 50, 0, "#0f151d", "fill-opacity='.8'"));
    var stats = new[] { ("Planes desde", "$500", "al mes"), ("Sucursales", "2", "Ciudad de México"), ("Entrada", "Con QR", "desde la app de socios") };
    for (var i = 0; i < stats.Length; i++)
    {
        var sx = 44 + i * 200;
        b.Append(Tx(sx, sy + 20, stats[i].Item1.ToUpperInvariant(), 9.5, light, 600, "fill-opacity='.55' letter-spacing='1'"));
        b.Append(Tx(sx, sy + 40, stats[i].Item2, 17, gold, 800, "font-style='italic'"));
        b.Append(Tx(sx + Wd(stats[i].Item2, 17) * 1.25 + 8, sy + 40, stats[i].Item3, 11, light, 400, "fill-opacity='.65'"));
    }

    // phone with the members app
    const int px = 650, pw = 168, ph = 300;
    var py = top + 64;
    b.Append("<g class='float'>");
    b.Append(Rc(px, py, pw, ph, 26, "#0b0f14", "stroke='#3b4552' stroke-width='3'"));
    b.Append(Rc(px + 8, py + 8, pw - 16, ph - 16, 20, "#1b2430"));
    b.Append(Rc(px + pw / 2 - 26, py + 14, 52, 12, 6, "#0b0f14"));
    b.Append(Tx(px + pw / 2, py + 54, "MI ACCESO", 13, light, 800, "text-anchor='middle' font-style='italic' letter-spacing='1'"));
    b.Append(Rc(px + 24, py + 70, pw - 48, pw - 48, 12, "#ffffff"));
    var rng = new Random(7); const int cells = 15; var cs = (pw - 64) / (double)cells;
    var qr = new StringBuilder();
    for (var r = 0; r < cells; r++)
        for (var c = 0; c < cells; c++)
        {
            var finder = (r < 4 && c < 4) || (r < 4 && c > 10) || (r > 10 && c < 4);
            var on = finder ? (r % 11 == 0 || r % 11 == 3 || c % 11 == 0 || c % 11 == 3 || ((r % 11 is 1 or 2) && (c % 11 is 1 or 2))) : rng.NextDouble() < .48;
            if (on) qr.Append($"<rect x='{F(px + 32 + c * cs)}' y='{F(py + 78 + r * cs)}' width='{F(cs + .3)}' height='{F(cs + .3)}'/>");
        }
    b.Append($"<g fill='{dark}'>{qr}</g>");
    b.Append(Tx(px + pw / 2, py + 214, "Juan Pérez", 12.5, light, 700, "text-anchor='middle'"));
    b.Append(Rc(px + 26, py + 228, pw - 52, 26, 13, gold, "fill-opacity='.18'"));
    b.Append(Tx(px + pw / 2, py + 245, "27 días de membresía", 11, gold, 700, "text-anchor='middle'"));
    b.Append("</g>");
    return new("#0f151d", light, "#8b95a3", "#0b0f14", "#2a3441", red2);
}

// EsCool management portal: maroon on white, Atenea emblem, collapsible sections and home cards.
Look EsCoolScreen(StringBuilder b, int top, int w, int bottom)
{
    const string maroon = "#800000", ink = "#515151", strong = "#2b2b2b", gold = "#eaaa00", line = "#e5e1dc";
    const int side = 200;
    b.Append(Rc(0, top, w, bottom - top, 0, "#f4f2ef"));
    b.Append(Rc(0, top, side, bottom - top, 0, "#ffffff") + $"<line x1='{side}' y1='{top}' x2='{side}' y2='{bottom}' stroke='{line}'/>");
    b.Append(Logo("escool", 18, top + 14, 30));
    b.Append(Tx(56, top + 36, "EsCool", 19, strong, 600));
    var my = top + 62.0;
    b.Append(Rc(10, my, side - 20, 28, 8, maroon));
    b.Append(Icon(Hero.Home, 20, my + 6, 16, "#fafafa", 1.6));
    b.Append(Tx(44, my + 18.5, "Inicio", 12, "#fafafa", 600));
    my += 38;
    foreach (var (section, items) in new[]
    {
        ("CONTENIDO", new[] { (Hero.Newspaper, "Noticias"), (Hero.Chat, "Foro") }),
        ("ACADÉMICO", new[] { (Hero.CalendarDays, "Periodos"), (Hero.Library, "Carreras"), (Hero.BookOpen, "Materias"), (Hero.UserGroup, "Grupos"), (Hero.Identification, "Alumnos") }),
        ("CALIFICACIONES", new[] { (Hero.PencilSquare, "Mis clases") }),
    })
    {
        b.Append(Tx(18, my + 10, section, 9.5, ink, 700, "fill-opacity='.7' letter-spacing='1'"));
        b.Append(Icon(Hero.ChevronDown, side - 32, my + 1, 11, ink, 2.5));
        my += 20;
        foreach (var (ic, label) in items)
        {
            b.Append(Icon(ic, 22, my + 4, 15, ink, 1.5));
            b.Append(Tx(46, my + 16, label, 12, ink));
            my += 25;
        }
        my += 6;
    }

    // top bar
    b.Append(Rc(side, top, w - side, 46, 0, "#ffffff") + $"<line x1='{side}' y1='{top + 46}' x2='{w}' y2='{top + 46}' stroke='{line}'/>");
    b.Append(Icon(Hero.Bars3, side + 18, top + 13, 20, ink, 1.6));
    b.Append(Icon(Hero.Moon, w - 190, top + 14, 18, ink, 1.6));
    b.Append($"<circle cx='{w - 146}' cy='{top + 23}' r='13' fill='{maroon}'/>");
    b.Append(Tx(w - 146, top + 27.5, "AD", 10.5, "#fafafa", 700, "text-anchor='middle'"));
    b.Append(Tx(w - 126, top + 27.5, "Administrador", 12, strong, 600));
    b.Append(Icon(Hero.ChevronDown, w - 30, top + 18, 10, ink, 2.5));

    // greeting card
    var cx = side + 24; var cw = w - side - 48;
    var gy = top + 66;
    b.Append(Rc(cx, gy, cw, 92, 16, "#ffffff", "filter='url(#sh)'"));
    b.Append(Rc(cx, gy, 5, 92, 2, maroon));
    b.Append(Tx(cx + 26, gy + 28, "BUENOS DÍAS", 10.5, maroon, 700, "letter-spacing='1.5'"));
    b.Append(Tx(cx + 26, gy + 58, "Administrador", 26, strong, 700, "class='pop'"));
    b.Append(Tx(cx + 26, gy + 78, "Portal de gestión en", 11.5, ink));
    var bx = cx + 26 + Wd("Portal de gestión en ", 11.5);
    foreach (var badge in new[] { "Desktop", "Windows" })
    {
        var bw = Wd(badge, 10.5) + 16;
        b.Append(Rc(bx, gy + 66, bw, 18, 9, maroon, "fill-opacity='.1'"));
        b.Append(Tx(bx + 8, gy + 79, badge, 10.5, maroon, 600));
        bx += bw + 6;
    }
    // Atenea emblem drawn large inside the greeting, like a watermark
    b.Append(Logo("escool", cx + cw - 104, gy + 6, 80, "opacity='.12'"));

    // home cards
    var hy = gy + 112;
    b.Append(Tx(cx, hy + 6, "CONTENIDO Y ACADÉMICO", 10, ink, 700, "fill-opacity='.7' letter-spacing='1.2'"));
    var cards = new[]
    {
        (Hero.Newspaper, "Noticias", "Publica avisos y noticias en el", "sitio público."),
        (Hero.CalendarDays, "Periodos", "Abre y cierra los cuatrimestres", "del ciclo escolar."),
        (Hero.UserGroup, "Grupos", "Grupos del periodo, cupo y", "alumnos inscritos."),
        (Hero.Chat, "Foro", "Modera los avisos del foro escolar", "del sitio público."),
        (Hero.Library, "Carreras", "Planes de estudio y número de", "cuatrimestres."),
        (Hero.Identification, "Alumnos", "Expedientes con matrícula,", "carrera y estado."),
    };
    var cardW = (cw - 24) / 3.0;
    for (var i = 0; i < cards.Length; i++)
    {
        var x = cx + (i % 3) * (cardW + 12); var y = hy + 18 + (i / 3) * 84;
        var (ic, title, l1, l2) = cards[i];
        b.Append($"<g class='pop' style='animation-delay:{F(.1 + i * .08)}s'>");
        b.Append(Rc(x, y, cardW, 74, 14, "#ffffff", "filter='url(#sh)'"));
        b.Append(Rc(x + 14, y + 15, 36, 36, 10, maroon, "fill-opacity='.1'"));
        b.Append(Icon(ic, x + 22, y + 23, 20, maroon, 1.6));
        b.Append(Tx(x + 62, y + 24, title, 13, strong, 700));
        var ly = y + 41.0;
        foreach (var dl in Wrap(l1 + " " + l2, 24).Take(3)) { b.Append(Tx(x + 62, ly, dl, 10, ink)); ly += 13; }
        b.Append("</g>");
    }
    return new("#ece8e3", strong, "#7a7470", "#262626", "#3a3a3a", gold);
}

// Compliance Control Center: daisyUI "emerald" dashboard with the wolf, OEA donut and CTPAT bars.
Look CccScreen(StringBuilder b, int top, int w, int bottom)
{
    const string base2 = "#e8e8e8", ink = "#333c4d", muted = "#6b7280", line = "#e5e7eb", green = "#66cc8a", blue = "#377cfb", nav = "#333c4d";
    const int side = 196;
    b.Append(Rc(0, top, w, bottom - top, 0, base2));
    b.Append(Rc(0, top, side, bottom - top, 0, "#ffffff") + $"<line x1='{side}' y1='{top}' x2='{side}' y2='{bottom}' stroke='{line}'/>");
    b.Append(Logo("ccc", 14, top + 12, 30));
    b.Append(Tx(52, top + 26, "Compliance Contro…", 12, ink, 700));
    b.Append(Tx(52, top + 40, "Auditoría mensual", 10, muted));
    var my = top + 58.0;
    b.Append(Rc(8, my, side - 16, 28, 7, nav));
    b.Append(Icon(Hero.Home, 18, my + 6, 16, "#ffffff", 1.7));
    b.Append(Tx(42, my + 18.5, "Inicio", 12, "#ffffff", 700));
    my += 36;
    foreach (var (module, items) in new[]
    {
        ("OEA", new[] { (Hero.ClipboardCheck, "Checklist mensual"), (Hero.Squares, "Matriz & Auditoría") }),
        ("CTPAT", new[] { (Hero.CheckCircle, "Revisión anual"), (Hero.ChartPie, "Dashboard"), (Hero.Squares, "Matriz") }),
    })
    {
        b.Append(Icon(Hero.ShieldCheck, 16, my + 2, 16, ink, 1.6));
        b.Append(Tx(40, my + 14, module, 12, ink, 500));
        b.Append($"<path d='M{side - 30} {my + 11}l4-4 4 4' stroke='{ink}' stroke-width='1.6' fill='none'/>");
        my += 26;
        b.Append($"<line x1='22' y1='{my - 4}' x2='22' y2='{my + items.Length * 26 - 8}' stroke='{line}'/>");
        foreach (var (ic, label) in items)
        {
            b.Append(Icon(ic, 34, my + 1, 15, ink, 1.5));
            b.Append(Tx(56, my + 13, label, 11.5, ink));
            my += 26;
        }
        my += 6;
    }
    b.Append(Icon(Hero.Moon, 18, bottom - 52, 15, ink, 1.6));
    b.Append(Tx(42, bottom - 40, "Modo oscuro", 11.5, ink));
    b.Append(Tx(16, bottom - 14, "v1.0.0", 10, muted));

    // header
    var cx = side + 26; var cw = w - side - 52;
    var hy = top + 18;
    b.Append($"<circle cx='{cx + 34}' cy='{hy + 36}' r='34' fill='#111' stroke='#e5e7eb' stroke-width='3'/>");
    b.Append($"<circle cx='{cx + 44}' cy='{hy + 30}' r='17' fill='#f4b400'/>");
    b.Append(Logo("ccc", cx + 8, hy + 10, 52));
    b.Append(Tx(cx + 84, hy + 18, "PANEL DE CONTROL", 9.5, muted, 600, "letter-spacing='1.5'"));
    b.Append(Tx(cx + 84, hy + 46, "Bienvenido, Anónimo", 24, ink, 800, "letter-spacing='-.4'"));
    b.Append(Tx(cx + 84, hy + 66, "Portal centralizado de módulos de cumplimiento — OEA y CTPAT.", 11.5, muted));
    b.Append(Tx(cx + cw, hy + 36, today.ToString("MMM yyyy", CultureInfo.InvariantCulture), 18, ink, 800, "text-anchor='end'"));

    // OEA donut card
    var ky = hy + 90; var kw = (cw - 14) / 2.0; const int kh = 196;
    b.Append(Rc(cx, ky, kw, kh, 14, "#ffffff", $"stroke='{line}'"));
    b.Append(Tx(cx + 18, ky + 26, "OEA — Estatus del mes", 12, ink, 700));
    b.Append(Tx(cx + 18, ky + 41, "33 actividades · RGCE 7.1.1", 10, muted));
    var parts = new[] { (21, green), (7, "#fbbd23"), (5, "#94a3b8") };
    double cxx = cx + kw / 2, cyy = ky + 118, r = 48, circ = 2 * Math.PI * r, off = 0;
    b.Append($"<g transform='rotate(-90 {F(cxx)} {F(cyy)})'>");
    foreach (var (n, col) in parts)
    {
        var len = circ * n / 33.0;
        b.Append($"<circle cx='{F(cxx)}' cy='{F(cyy)}' r='{F(r)}' fill='none' stroke='{col}' stroke-width='22' stroke-dasharray='{F(len - 2)} {F(circ)}' stroke-dashoffset='{F(-off)}' class='draw'/>");
        off += len;
    }
    b.Append("</g>");
    b.Append(Tx(cxx, cyy + 6, "64%", 16, ink, 800, "text-anchor='middle'"));
    b.Append(Rc(cx + kw - 58, ky + 14, 42, 20, 10, green, "fill-opacity='.18'"));
    b.Append(Tx(cx + kw - 37, ky + 28, "64%", 10.5, "#1f7a4d", 700, "text-anchor='middle'"));

    // CTPAT bars card
    var bx = cx + kw + 14;
    b.Append(Rc(bx, ky, kw, kh, 14, "#ffffff", $"stroke='{line}'"));
    b.Append(Tx(bx + 18, ky + 26, "CTPAT — Avance por criterio", 12, ink, 700));
    b.Append(Tx(bx + 18, ky + 41, "139 preguntas · revisión anual", 10, muted));
    b.Append(Rc(bx + kw - 62, ky + 14, 46, 20, 10, blue, "fill-opacity='.14'"));
    b.Append(Tx(bx + kw - 39, ky + 28, "86/139", 10, blue, 700, "text-anchor='middle'"));
    var crit = new[] { ("Risk Assessment", .9), ("Procedural Security", .75), ("Physical Security", .6), ("Personnel Security", .8), ("Cybersecurity", .45), ("Business Partners", .55), ("Access Controls", .35) };
    for (var i = 0; i < crit.Length; i++)
    {
        var y = ky + 62 + i * 18.5;
        b.Append(Tx(bx + 124, y + 9, crit[i].Item1, 9.5, ink, 400, "text-anchor='end'"));
        b.Append(Rc(bx + 132, y, kw - 152, 11, 3, "#f1f5f9"));
        b.Append(Rc(bx + 132, y, (kw - 152) * crit[i].Item2, 11, 3, blue, $"class='grow' style='animation-delay:{F(i * .08)}s'"));
    }

    // modules row
    var my2 = ky + kh + 14;
    foreach (var (i, tag, title, col) in new[] { (0, "OEA", "OEA — Checklist mensual", green), (1, "CTPAT", "CTPAT — Revisión anual", blue) })
    {
        var x = cx + i * (kw + 14);
        b.Append(Rc(x, my2, kw, 50, 14, "#ffffff", $"stroke='{line}'"));
        b.Append(Rc(x + 12, my2 + 9, 32, 32, 8, col));
        b.Append(Tx(x + 28, my2 + 29, tag, tag.Length > 3 ? 7.5 : 10, "#ffffff", 800, "text-anchor='middle'"));
        b.Append(Tx(x + 54, my2 + 30, title, 12.5, ink, 700));
    }
    return new("#f3f4f6", ink, muted, "#1f2937", "#374151", green);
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

record Look(string Bar, string Ink, string Dim, string Foot, string Line, string Accent);

record ProjectInfo(string Key, string Repo, string Title, string Alt, string[] Tech, string Status);

partial class Program
{
    static readonly ProjectInfo[] Projects =
    [
        new("rumbokit", "RumboKit.Web", "RumboKit", "RumboKit: travel-agency site kit with bookings, PayPal deposits, Google sign-in and an admin panel",
            ["ASP.NET Core MVC", "EF Core", "Tailwind + daisyUI", "PayPal"], "travel-agency kit"),
        new("sparta", "Sparta", "Sparta", "Sparta: multi-tenant platform for gym chains with JWT, six roles and QR check-in",
            ["ASP.NET Core", "Blazor", ".NET MAUI", "SQL Server"], "multi-tenant SaaS"),
        new("escool", "EsCool", "EsCool", "EsCool: school management system built as a modular monolith on .NET Aspire",
            [".NET Aspire", "Blazor", ".NET MAUI", "PostgreSQL"], "9 modules"),
        new("ccc", "ComplianceControlCenterDash", "Compliance Control Center", "Compliance Control Center: OEA and CTPAT customs-compliance tracker with live collaboration",
            ["Blazor Server", "SignalR", "EF Core", "Identity"], "33 OEA · 139 CTPAT"),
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
    public const string Map = "M9 6.75V15m6-6v8.25m.503 3.498 4.875-2.437c.381-.19.622-.58.622-1.006V4.82c0-.836-.88-1.38-1.628-1.006l-3.869 1.934c-.317.159-.69.159-1.006 0L9.503 3.252a1.125 1.125 0 0 0-1.006 0L3.622 5.689C3.24 5.88 3 6.270 3 6.695V19.18c0 .836.88 1.38 1.628 1.006l3.869-1.934c.317-.159.69-.159 1.006 0l4.994 2.497c.317.158.69.158 1.006 0Z";
    public const string Ticket = "M16.5 6v.75m0 3v.75m0 3v.75m0 3V18m-9-5.25h5.25M7.5 15h3M3.375 5.25c-.621 0-1.125.504-1.125 1.125v3.026a2.999 2.999 0 0 1 0 5.198v3.026c0 .621.504 1.125 1.125 1.125h17.25c.621 0 1.125-.504 1.125-1.125v-3.026a2.999 2.999 0 0 1 0-5.198V6.375c0-.621-.504-1.125-1.125-1.125H3.375Z";
    public const string Swatch = "M4.098 19.902a3.75 3.75 0 0 0 5.304 0l6.401-6.402M6.75 21A3.75 3.75 0 0 1 3 17.25V4.125C3 3.504 3.504 3 4.125 3h5.25c.621 0 1.125.504 1.125 1.125v4.072M6.75 21a3.750 3.750 0 0 0 3.75-3.75V8.197M6.75 21h13.125c.621 0 1.125-.504 1.125-1.125v-5.25c0-.621-.504-1.125-1.125-1.125h-4.072M10.5 8.197l2.88-2.88c.438-.439 1.15-.439 1.59 0l3.712 3.713c.44.44.44 1.152 0 1.59l-2.879 2.88M6.75 17.25h.008v.008H6.75v-.008Z";
    public const string Sparkles = "M9.813 15.904 9 18.75l-.813-2.846a4.5 4.5 0 0 0-3.09-3.09L2.25 12l2.846-.813a4.5 4.5 0 0 0 3.09-3.090L9 5.25l.813 2.846a4.5 4.5 0 0 0 3.09 3.09L15.75 12l-2.846.813a4.5 4.5 0 0 0-3.09 3.09ZM18.259 8.715 18 9.75l-.259-1.035a3.375 3.375 0 0 0-2.455-2.456L14.25 6l1.036-.259a3.375 3.375 0 0 0 2.455-2.456L18 2.25l.259 1.035a3.375 3.375 0 0 0 2.456 2.456L21.75 6l-1.035.259a3.375 3.375 0 0 0-2.456 2.456Z";
    public const string Banknotes = "M2.25 18.75a60.07 60.07 0 0 1 15.797 2.101c.727.198 1.453-.342 1.453-1.096V18.75M3.75 4.5v.75A.75.75 0 0 1 3 6h-.75m0 0v-.375c0-.621.504-1.125 1.125-1.125H20.25M2.25 6v9m18-10.5v.75c0 .414.336.75.75.75h.75m-1.5-1.5h.375c.621 0 1.125.504 1.125 1.125v9.75c0 .621-.504 1.125-1.125 1.125h-.375m1.5-1.5H21a.75.75 0 0 0-.75.75v.75m0 0H3.75m0 0h-.375a1.125 1.125 0 0 1-1.125-1.125V15m1.5 1.5v-.75A.75.75 0 0 0 3 15h-.75M15 10.5a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z";
    public const string CalendarDays = "M6.75 3v2.25M17.25 3v2.25M3 18.75V7.5a2.25 2.25 0 0 1 2.25-2.25h13.5A2.25 2.25 0 0 1 21 7.5v11.25m-18 0A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75m-18 0v-7.5A2.25 2.25 0 0 1 5.25 9h13.5A2.25 2.25 0 0 1 21 11.25v7.5";
    public const string Chat = "M20.25 8.511c.884.284 1.5 1.128 1.5 2.097v4.286c0 1.136-.847 2.1-1.98 2.193-.34.027-.68.052-1.02.072v3.091l-3-3c-1.354 0-2.694-.055-4.02-.163a2.115 2.115 0 0 1-.825-.242m9.345-8.334a2.126 2.126 0 0 0-.476-.095 48.64 48.64 0 0 0-8.048 0c-1.131.094-1.976 1.057-1.976 2.192v4.286c0 .837.46 1.58 1.155 1.951m9.345-8.334V6.637c0-1.621-1.152-3.026-2.76-3.235A48.455 48.455 0 0 0 11.25 3c-2.115 0-4.198.137-6.24.402-1.608.209-2.76 1.614-2.76 3.235v6.226c0 1.621 1.152 3.026 2.76 3.235.577.075 1.157.14 1.74.194V21l4.155-4.155";
    public const string MapPin = "M15 10.5a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z M19.5 10.5c0 7.142-7.5 11.25-7.5 11.25S4.5 17.642 4.5 10.5a7.5 7.5 0 1 1 15 0Z";
    public const string Newspaper = "M12 7.5h1.5m-1.5 3h1.5m-7.5 3h7.5m-7.5 3h7.5m3-9h3.375c.621 0 1.125.504 1.125 1.125V18a2.25 2.25 0 0 1-2.25 2.25M16.5 7.5V18a2.25 2.25 0 0 0 2.25 2.25M16.5 7.5V4.875c0-.621-.504-1.125-1.125-1.125H4.125C3.504 3.75 3 4.254 3 4.875V18a2.25 2.25 0 0 0 2.25 2.25h13.5M6 7.5h3v3H6v-3Z";
    public const string Library = "M12 21v-8.25M15.75 21v-8.25M8.25 21v-8.25M3 9l9-6 9 6m-1.5 12V10.332A48.36 48.36 0 0 0 12 9.75c-2.551 0-5.056.2-7.5.582V21M3 21h18M12 6.75h.008v.008H12V6.75Z";
    public const string UserGroup = "M18 18.72a9.094 9.094 0 0 0 3.741-.479 3 3 0 0 0-4.682-2.72m.94 3.198.001.031c0 .225-.012.447-.037.666A11.944 11.944 0 0 1 12 21c-2.17 0-4.207-.576-5.963-1.584A6.062 6.062 0 0 1 6 18.719m12 0a5.971 5.971 0 0 0-.941-3.197m0 0A5.995 5.995 0 0 0 12 12.75a5.995 5.995 0 0 0-5.058 2.772m0 0a3 3 0 0 0-4.681 2.72 8.986 8.986 0 0 0 3.74.477m.94-3.197a5.971 5.971 0 0 0-.94 3.197M15 6.75a3 3 0 1 1-6 0 3 3 0 0 1 6 0Zm6 3a2.25 2.25 0 1 1-4.5 0 2.25 2.25 0 0 1 4.5 0Zm-13.5 0a2.25 2.25 0 1 1-4.5 0 2.25 2.25 0 0 1 4.5 0Z";
    public const string Identification = "M15 9h3.75M15 12h3.75M15 15h3.75M4.5 19.5h15a2.25 2.25 0 0 0 2.25-2.25V6.75A2.25 2.25 0 0 0 19.5 4.5h-15a2.25 2.25 0 0 0-2.25 2.25v10.5A2.25 2.25 0 0 0 4.5 19.5Zm6-10.125a1.875 1.875 0 1 1-3.75 0 1.875 1.875 0 0 1 3.75 0Zm1.294 6.336a6.721 6.721 0 0 1-3.17.789 6.721 6.721 0 0 1-3.168-.789 3.376 3.376 0 0 1 6.338 0Z";
    public const string PencilSquare = "m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L10.582 16.07a4.5 4.5 0 0 1-1.897 1.13L6 18l.8-2.685a4.5 4.5 0 0 1 1.13-1.897l8.932-8.931Zm0 0L19.5 7.125M18 14v4.75A2.25 2.25 0 0 1 15.75 21H5.25A2.25 2.25 0 0 1 3 18.75V8.25A2.25 2.25 0 0 1 5.25 6H10";
    public const string Bars3 = "M3.75 6.75h16.5M3.75 12h16.5m-16.5 5.25h16.5";
    public const string Moon = "M21.752 15.002A9.72 9.72 0 0 1 18 15.75c-5.385 0-9.75-4.365-9.75-9.75 0-1.33.266-2.597.748-3.752A9.753 9.753 0 0 0 3 11.25C3 16.635 7.365 21 12.75 21a9.753 9.753 0 0 0 9.002-5.998Z";
    public const string ShieldCheck = "M9 12.75 11.25 15 15 9.75m-3-7.036A11.959 11.959 0 0 1 3.598 6 11.99 11.99 0 0 0 3 9.749c0 5.592 3.824 10.29 9 11.623 5.176-1.332 9-6.03 9-11.622 0-1.31-.21-2.571-.598-3.751h-.152c-3.196 0-6.1-1.248-8.25-3.285Z";
    public const string CheckCircle = "M9 12.75 11.25 15 15 9.75M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0Z";
    public const string ChartPie = "M10.5 6a7.5 7.5 0 1 0 7.5 7.5h-7.5V6Z M13.5 10.5H21A7.5 7.5 0 0 0 13.5 3v7.5Z";
    public const string Squares = "M3.75 6A2.25 2.25 0 0 1 6 3.75h2.25A2.25 2.25 0 0 1 10.5 6v2.25a2.25 2.25 0 0 1-2.25 2.25H6a2.25 2.25 0 0 1-2.25-2.25V6ZM3.75 15.75A2.25 2.25 0 0 1 6 13.5h2.25a2.25 2.25 0 0 1 2.25 2.25V18a2.25 2.25 0 0 1-2.25 2.25H6A2.25 2.25 0 0 1 3.75 18v-2.25ZM13.5 6a2.25 2.25 0 0 1 2.25-2.25H18A2.25 2.25 0 0 1 20.25 6v2.25A2.25 2.25 0 0 1 18 10.5h-2.25a2.25 2.25 0 0 1-2.25-2.25V6ZM13.5 15.75a2.25 2.25 0 0 1 2.25-2.25H18a2.25 2.25 0 0 1 2.25 2.25V18A2.25 2.25 0 0 1 18 20.25h-2.25A2.25 2.25 0 0 1 13.5 18v-2.25Z";
    public const string ClipboardCheck = "M11.35 3.836c-.065.21-.1.433-.1.664 0 .414.336.75.75.75h4.5a.75.75 0 0 0 .75-.75 2.25 2.25 0 0 0-.1-.664m-5.8 0A2.251 2.251 0 0 1 13.5 2.25H15c1.012 0 1.867.668 2.15 1.586m-5.8 0c-.376.023-.75.05-1.124.08C9.095 4.01 8.25 4.973 8.25 6.108V8.25m8.9-4.414c.376.023.75.05 1.124.08 1.131.094 1.976 1.057 1.976 2.192V16.5A2.25 2.25 0 0 1 18 18.75h-2.25m-7.5-10.5H4.875c-.621 0-1.125.504-1.125 1.125v11.25c0 .621.504 1.125 1.125 1.125h9.75c.621 0 1.125-.504 1.125-1.125V18.75m-7.5-10.5h6.375c.621 0 1.125.504 1.125 1.125v9.375m-8.25-3 1.5 1.5 3-3.75";
}
