using System;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

static class RelayHome
{
    public static void Map(WebApplication app)
    {
        // Publishing repository details is opt-in. Private deployments make no
        // requests to the public service or GitHub, including when this page opens.
        var repository = Environment.GetEnvironmentVariable("NGG_PUBLIC_REPO") ?? "";
        var commit = Environment.GetEnvironmentVariable("RENDER_GIT_COMMIT") ?? "";
        bool published = Regex.IsMatch(repository, @"\A[a-zA-Z0-9_-]+/[a-zA-Z0-9_-][a-zA-Z0-9_.-]*\z")
            && Regex.IsMatch(commit, @"\A[a-f0-9]{40}\z");
        string link = published ? "https://github.com/" + repository + "/tree/" + commit : null;
        string attribution = published ? $"""
            <div class="foot"><a class="source" href="{link}">View server source ↗</a>
            <a class="hash" href="https://github.com/{repository}/commit/{commit}">Revision {commit.Substring(0,12)}</a></div>
            <p class="note">Render reports this revision. A revision link alone cannot prove which binary is running.</p>
            """ : "<p>Ask the operator for the source revision of this deployment.</p>";
        string page = $$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>NGG • Two-player relay</title>
        <style>
        *{box-sizing:border-box}body{margin:0;font:17px/1.58 system-ui,sans-serif;background:#102e2d;color:#f7f5e5}
        main{margin:auto;max-width:810px;padding:clamp(24px,7vw,74px) 24px}
        header,.foot{display:flex;gap:18px;align-items:center;justify-content:space-between;flex-wrap:wrap}
        header{font:600 14px/1.4 monospace;letter-spacing:.09em;padding-bottom:20px;border-bottom:1px solid #527770}
        header a{color:#9ae7bf}h1{font-size:clamp(36px,7vw,64px);line-height:1.04;letter-spacing:-.05em;margin:38px 0 16px}
        p{max-width:62ch;color:#cfdfd7}strong{color:#fff4be}
        .foot{justify-content:flex-start;margin-top:32px}.hash{font:15px monospace;color:#b2e3de}
        .source{display:inline-block;padding:13px 20px;border-radius:9px;color:#102e2d;background:#fbe283;font-weight:700;text-decoration:none}
        .source:hover{background:#fff2b9}.note{font-size:14px}svg{display:block;width:100%;margin:22px 0}
        </style></head>
        <body><main><header><span>NGG / RELAY 0.4.1</span><a href="/healthz">Health check</a></header>
        <h1>Two players, one room.</h1>
        <p>Open <strong>F2 → Internet</strong> in the game. One player creates a room and sends the confirmed invite to a friend. The other pastes it and joins. Keep the full invite private.</p>
        <svg viewBox="0 0 720 118" aria-hidden="true">
        <rect width="720" height="118" rx="18" fill="#1b4b43"/>
        <path d="M65 84 Q238 -44 360 86 Q500 -34 649 82" stroke="#f0f7de" stroke-width="3" stroke-dasharray="7 8" fill="none"/>
        <ellipse cx="65" cy="90" rx="42" ry="11" fill="#87c69a"/><ellipse cx="650" cy="90" rx="42" ry="11" fill="#87c69a"/>
        <circle cx="65" cy="78" r="11" fill="#fff9df"/><path d="M650 90 V26" stroke="#fff9df" stroke-width="4"/>
        <path d="M652 26 l36 13 -36 11Z" fill="#ffcb6c"/><circle cx="360" cy="84" r="14" fill="#fbe283"/>
        <circle cx="360" cy="84" r="5" fill="#1b4b43"/></svg>
        <p><strong>What travels through here?</strong> The relay pairs two connections and forwards game data. There is no lobby directory. Each player connects to the service instead of exchanging home addresses.</p>
        <p>The hosting provider can see connection metadata, including IP addresses. TLS protects the connection to the service. The relay can see forwarded data. The application keeps active rooms in memory and omits invites and gameplay from its logs.</p>
        {{attribution}}</main></body></html>
        """;
        app.Use(async (context, next) => {
            context.Response.Headers["Cache-Control"]="no-store";
            context.Response.Headers["X-Content-Type-Options"]="nosniff";
            context.Response.Headers["Referrer-Policy"]="no-referrer";
            context.Response.Headers["Content-Security-Policy"]="default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            await next();
        });
        app.MapGet("/", () => Results.Content(page,"text/html; charset=utf-8"));
        app.MapGet("/healthz", () => Results.Json(new {
            status="ok", protocol="NGGR4", legacy="NGGR3", version="0.4.1",
            revision=published?commit:null, source=link
        }));
    }
}
