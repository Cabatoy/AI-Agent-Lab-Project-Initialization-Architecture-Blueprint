using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Tests;

public class PersonalConversationHttpTests
{
    [Fact]
    public async Task AnonymousRequestsAreRejectedWithoutAccessingDatabase()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthentication(HicUserSession.Scheme).AddCookie(HicUserSession.Scheme, options =>
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = 401;
                return Task.CompletedTask;
            });
        builder.Services.AddAuthorization(options => options.AddPolicy("HicUser", policy =>
            policy.AddAuthenticationSchemes(HicUserSession.Scheme).RequireAuthenticatedUser()));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        PersonalConversationEndpoints.Map(app, "invalid", "https://hic.example.test");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/personal/conversations")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/personal/conversations/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/personal/conversations", new { title = "chat" })).StatusCode);
        var messages = $"/personal/conversations/{Guid.NewGuid()}/messages";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(messages)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync(messages, new { text = "note" })).StatusCode);
    }

    [PostgresFact]
    public async Task SessionsCanOnlyCreateListAndReadTheirOwnConversations()
    {
        await TaskTransitionPostgresTests.WithDatabase(async (cs, db, _) =>
        {
            try
            {
                await db.ExecuteAsync(UserIdentitySchema.MigrationSql);
                await db.ExecuteAsync(HicUserSessionSchema.MigrationSql);
                await db.ExecuteAsync(PersonalConversationSchema.MigrationSql);
                using (var stream = typeof(PersonalConversationSchema).Assembly.GetManifestResourceStream("PersonalConversationMessageMigration")!)
                using (var reader = new StreamReader(stream))
                    await db.ExecuteAsync(await reader.ReadToEndAsync());
                var a = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "alice@example.test", "alice")).Identity);
                var b = Assert.IsType<UserIdentity>((await UserIdentityStore.CreateAsync(cs, "bob@example.test", "bob")).Identity);
                var sessions = new HicUserSessionStore(cs);
                var aSession = Guid.NewGuid();
                var bSession = Guid.NewGuid();
                await sessions.CreateAsync(aSession, a.Id, DateTime.UtcNow.AddMinutes(10));
                await sessions.CreateAsync(bSession, b.Id, DateTime.UtcNow.AddMinutes(10));

                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddAntiforgery(options => options.HeaderName = HicUserSession.CsrfHeaderName);
                builder.Services.AddAuthentication(HicUserSession.Scheme).AddCookie(HicUserSession.Scheme, options =>
                {
                    options.Events.OnValidatePrincipal = async context =>
                    {
                        if (!HicUserSessionStore.TryGetSession(context.Principal!, out var session, out var user) ||
                            !await sessions.IsActiveAsync(session, user))
                            context.RejectPrincipal();
                    };
                    options.Events.OnRedirectToLogin = context =>
                    {
                        context.Response.StatusCode = 401;
                        return Task.CompletedTask;
                    };
                });
                builder.Services.AddAuthorization(options => options.AddPolicy("HicUser", policy =>
                    policy.AddAuthenticationSchemes(HicUserSession.Scheme).RequireAuthenticatedUser()));
                await using var app = builder.Build();
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.MapGet("/test-login/{user:guid}/{session:guid}", async (HttpContext context, Guid user, Guid session) =>
                {
                    var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                        new Claim(HicUserSession.SessionClaim, session.ToString())
                    ], HicUserSession.Scheme));
                    await context.SignInAsync(HicUserSession.Scheme, principal);
                });
                app.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
                    Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
                PersonalConversationEndpoints.Map(app, cs, "https://hic.example.test");
                await app.StartAsync();
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var clientA = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
                using var clientB = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
                await clientA.GetAsync($"/test-login/{a.Id}/{aSession}");
                await clientB.GetAsync($"/test-login/{b.Id}/{bSession}");
                clientA.DefaultRequestHeaders.Add("Origin", "https://attacker.example.test");
                Assert.Equal(HttpStatusCode.Forbidden,
                    (await clientA.PostAsJsonAsync("/personal/conversations", new { title = "chat" })).StatusCode);
                clientA.DefaultRequestHeaders.Remove("Origin");
                clientA.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await clientA.PostAsJsonAsync("/personal/conversations", new { title = "chat" })).StatusCode);
                var csrf = await clientA.GetFromJsonAsync<CsrfResult>("/csrf");
                clientA.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrf!.Token);
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await clientA.PostAsJsonAsync("/personal/conversations", new { title = "  " })).StatusCode);

                var created = await clientA.PostAsJsonAsync("/personal/conversations",
                    new { title = "Alice chat", ownerId = b.Id });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var conversation = await created.Content.ReadFromJsonAsync<PersonalConversation>();
                Assert.NotNull(conversation);
                Assert.Contains((await clientA.GetFromJsonAsync<PersonalConversation[]>("/personal/conversations"))!,
                    x => x.Id == conversation.Id);
                Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync($"/personal/conversations/{conversation.Id}")).StatusCode);
                Assert.Empty((await clientB.GetFromJsonAsync<PersonalConversation[]>("/personal/conversations"))!);
                Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/personal/conversations/{conversation.Id}")).StatusCode);
                var messages = $"/personal/conversations/{conversation.Id}/messages";
                var csrfB = await clientB.GetFromJsonAsync<CsrfResult>("/csrf");
                clientB.DefaultRequestHeaders.Add("Origin", "https://hic.example.test");
                clientB.DefaultRequestHeaders.Add(HicUserSession.CsrfHeaderName, csrfB!.Token);
                Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync(messages)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound,
                    (await clientB.PostAsJsonAsync(messages, new { text = "intrusion" })).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest,
                    (await clientA.PostAsJsonAsync(messages, new { text = "   " })).StatusCode);
                var messageResponse = await clientA.PostAsJsonAsync(messages, new { text = "  My private note  ", ownerId = b.Id });
                Assert.Equal(HttpStatusCode.Created, messageResponse.StatusCode);
                var readBack = await clientA.GetFromJsonAsync<MessageResult[]>(messages);
                Assert.Single(readBack!);
                Assert.Equal("  My private note  ", readBack![0].Text);
                var newSession = Guid.NewGuid();
                await sessions.CreateAsync(newSession, a.Id, DateTime.UtcNow.AddMinutes(10));
                using var relogin = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
                await relogin.GetAsync($"/test-login/{a.Id}/{newSession}");
                Assert.Equal("  My private note  ", (await relogin.GetFromJsonAsync<MessageResult[]>(messages))!.Single().Text);
                await sessions.RevokeAsync(aSession);
                Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync($"/personal/conversations/{conversation.Id}")).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync(messages)).StatusCode);
            }
            finally
            {
                await db.ExecuteAsync("drop table if exists hic_personal_conversation_messages restrict;");
                await db.ExecuteAsync("drop table if exists hic_personal_conversations restrict;");
                await db.ExecuteAsync("drop table if exists hic_user_sessions restrict;");
                await db.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
    }

    private sealed record CsrfResult(string Token);
    private sealed record MessageResult(Guid Id, string Text, DateTime CreatedAtUtc);
}
