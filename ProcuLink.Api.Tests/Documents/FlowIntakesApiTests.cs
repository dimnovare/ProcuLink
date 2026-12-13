using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ProcuLink.Api.Services.Documents.Intake;
using ProcuLink.Api.Contracts;
using ProcuLink.Api.Tests.Integration;
using ProcuLink.Core.Documents;
using ProcuLink.Core.Entities;
using ProcuLink.Core.Constants;
using ProcuLink.Infrastructure;
using Xunit;

namespace ProcuLink.Api.Tests.Documents;

[Collection("postgres-container")]
public class FlowIntakesApiTests(DocumentEngineTestFactory factory) : IClassFixture<DocumentEngineTestFactory>
{
    private static readonly Guid Org = DocumentEngineTestFactory.OrgA;

    private async Task<(HttpClient Http, Guid FlowId)> NewFlow()
    {
        var http = factory.ClientFor(Org);
        var created = await http.PostAsJsonAsync("/api/flows", new CreateFlowRequest("Intake flow"));
        return (http, (await created.Content.ReadFromJsonAsync<FlowDto>(DocumentJson.Options))!.Id);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task First_get_creates_one_flow_address_and_second_get_returns_it()
    {
        var (http, flowId) = await NewFlow();

        var first = await Body(await http.GetAsync($"/api/flows/{flowId}/intakes"));
        var second = await Body(await http.GetAsync($"/api/flows/{flowId}/intakes"));

        var addr = first.EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "email").GetProperty("address").GetString();
        addr.Should().NotBeNullOrWhiteSpace();
        second.EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "email").GetProperty("address").GetString().Should().Be(addr);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
        db.OrgInboundAddresses.Count(a => a.FlowId == flowId && a.Kind == InboundAddressKind.Flow).Should().Be(1);

        // A new address revokes the old one, and the org's own Settings list never shows flow addresses.
        var emailId = first.EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "email").GetProperty("id").GetGuid();
        var rotated = await Body(await http.PostAsync($"/api/flows/{flowId}/intakes/{emailId}/new-address", null));
        rotated.GetProperty("address").GetString().Should().NotBe(addr);
        db.OrgInboundAddresses.Count(a => a.FlowId == flowId && a.RevokedAt == null).Should().Be(1);
        (await http.DeleteAsync($"/api/flows/{flowId}/intakes/{emailId}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Inbound_email_webhook_refuses_a_missing_token_before_reading_the_body()
    {
        using var content = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json");
        var response = await factory.CreateClient().PostAsync("/api/inbound-email/postmark", content);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the body used to be parsed first, so a malformed one answered 400");
    }

    [Fact]
    public async Task A_workspace_can_have_at_most_ten_pickups()
    {
        var http = factory.ClientFor(DocumentEngineTestFactory.OrgB);
        var created = await http.PostAsJsonAsync("/api/flows", new CreateFlowRequest("Pickup cap"));
        var flowId = (await created.Content.ReadFromJsonAsync<FlowDto>(DocumentJson.Options))!.Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
            var now = DateTime.UtcNow;
            for (var n = 0; n < 10; n++)
                db.FlowIntakes.Add(new FlowIntake { Id = Guid.NewGuid(), OrgId = DocumentEngineTestFactory.OrgB, FlowId = flowId, Kind = IntakeKind.Pickups[n % IntakeKind.Pickups.Length], CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        var refused = await http.PostAsJsonAsync($"/api/flows/{flowId}/intakes", new
        {
            kind = "sftp", config = new { host = "sftp.example.test", username = "u" }, credentials = new { password = "pw" },
        });

        refused.StatusCode.Should().Be((HttpStatusCode)422);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("You can have up to 10 pickups in a workspace.");
    }

    [Fact]
    public async Task Pickup_credentials_are_kept_secret()
    {
        var (http, flowId) = await NewFlow();
        var url = $"/api/flows/{flowId}/intakes";
        var created = await http.PostAsJsonAsync(url, new
        {
            kind = "sftp", config = new { host = "sftp.example.test", username = "u", junk = 1 }, credentials = new { password = "s3cret" },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var text = await created.Content.ReadAsStringAsync();
        text.Should().NotContain("s3cret").And.Contain("\"hasCredentials\":true").And.NotContain("junk").And.Contain("\"port\":22");
        var id = JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();

        string? Saved()
        {
            using var scope = factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>().Set<FlowIntake>().Single(i => i.Id == id).EncryptedCredentials;
        }

        var before = Saved();
        var put = await http.PutAsJsonAsync($"{url}/{id}", new
        {
            kind = "sftp", config = new { host = "sftp.example.test", username = "u", directory = "/in" }, credentials = (object?)null,
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        Saved().Should().Be(before);

        var moved = await http.PutAsJsonAsync($"{url}/{id}", new { kind = "sftp", config = new { host = "other.example.test", username = "u" } });
        moved.StatusCode.Should().Be((HttpStatusCode)422);
        var body = await moved.Content.ReadAsStringAsync();
        body.Should().Contain("invalid_intake").And.Contain("Enter the password again when you change the server or user name.");
        Saved().Should().Be(before);
        string Pins()
        {
            using var scope = factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>().Set<FlowIntake>().Single(i => i.Id == id).ConfigJson;
        }

        // A pin saved for the old server is dropped by a server change that pins nothing, and replaced by one that does.
        (await http.PutAsJsonAsync($"{url}/{id}", new
        {
            kind = "sftp", config = new { host = "sftp.example.test", username = "u", hostKeyFingerprints = new[] { "SHA256:old" } },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        Pins().Should().Contain("SHA256:old");
        (await http.PutAsJsonAsync($"{url}/{id}", new
        {
            kind = "sftp", config = new { host = "other.example.test", username = "u" }, credentials = new { password = "new" },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        Pins().Should().Contain("\"hostKeyFingerprints\":[]");
        (await http.PutAsJsonAsync($"{url}/{id}", new
        {
            kind = "sftp", config = new { host = "third.example.test", username = "u", hostKeyFingerprints = new[] { "SHA256:new" } },
            credentials = new { password = "new" },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        Pins().Should().Contain("\"hostKeyFingerprints\":[\"SHA256:new\"]");

        (await http.PostAsJsonAsync(url, new { kind = "sftp", config = new { host = "h" } })).StatusCode.Should().Be((HttpStatusCode)422);
        (await http.PostAsJsonAsync(url, new { kind = "email", config = new { } })).StatusCode.Should().Be((HttpStatusCode)422);
        (await http.PostAsJsonAsync(url, new { kind = "s3", config = new { bucket = "b", accessKeyId = "k", serviceUrl = "http://169.254.169.254" }, credentials = new { secretKey = "s" } }))
            .StatusCode.Should().Be((HttpStatusCode)422);
        (await http.PostAsJsonAsync(url, new { kind = "api", config = new { webhookUrl = "http://example.test/hook" } }))
            .StatusCode.Should().Be((HttpStatusCode)422);

        var member = factory.ClientFor(Org);
        member.DefaultRequestHeaders.Remove(RbacTestAuthHandler.RoleHeader);
        member.DefaultRequestHeaders.Add(RbacTestAuthHandler.RoleHeader, "org:member");
        var denied = await member.PostAsJsonAsync(url, new { kind = "api", config = new { } });
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.Content.ReadAsStringAsync()).Should().Contain("requires_org_admin");
    }

    [Fact]
    public async Task Test_connection_lists_without_claiming()
    {
        var (http, flowId) = await NewFlow();
        var url = $"/api/flows/{flowId}/intakes";
        var created = await Body(await http.PostAsJsonAsync(url, new
        {
            kind = "sftp", config = new { host = "sftp.example.test", username = "u" }, credentials = new { password = "pw" },
        }));
        var id = created.GetProperty("id").GetGuid();
        factory.Pickup.Setup(s => s.OpenAsync(It.IsAny<FlowIntake>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(factory.PickupSession.Object);
        factory.PickupSession.Setup(s => s.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new PickupFile("path:/in/a.csv", "a.csv", "/in/a.csv"), new PickupFile("path:/in/b.pdf", "b.pdf", "/in/b.pdf"),
            new PickupFile("path:/in/c.docx", "c.docx", "/in/c.docx"),
        });

        var ok = await Body(await http.PostAsync($"{url}/{id}/test", null));
        ok.GetProperty("success").GetBoolean().Should().BeTrue();
        ok.GetProperty("message").GetString().Should().Contain("2 file(s) waiting");
        factory.PickupSession.Verify(s => s.DownloadAsync(It.IsAny<PickupFile>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>().FlowIntakeItems.Count(i => i.ScopeId == id).Should().Be(0);

        factory.Pickup.Setup(s => s.OpenAsync(It.IsAny<FlowIntake>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Connection refused"));
        var failed = await Body(await http.PostAsync($"{url}/{id}/test", null));
        failed.GetProperty("success").GetBoolean().Should().BeFalse();
        failed.GetProperty("message").GetString().Should().Be("Couldn't connect to sftp.example.test: Connection refused");

        var email = (await Body(await http.GetAsync(url))).EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "email").GetProperty("id").GetGuid();
        (await http.PostAsync($"{url}/{email}/test", null)).StatusCode.Should().Be((HttpStatusCode)422);
    }

    [Fact]
    public async Task Outlook_pickup_needs_its_own_account_and_holds_it()
    {
        var (http, flowId) = await NewFlow();
        Guid google = Guid.NewGuid(), outlook = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
            db.LinkedAccounts.AddRange(
                new LinkedAccount { Id = google, OrgId = Org, Provider = "google", Subject = "g-" + google, Email = "user@example.com", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
                new LinkedAccount { Id = outlook, OrgId = Org, Provider = "outlook", Subject = "m-" + outlook, Email = "user@example.com", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var url = $"/api/flows/{flowId}/intakes";

        var wrong = await http.PostAsJsonAsync(url, new { kind = "outlook", config = new { accountId = google } });
        wrong.StatusCode.Should().Be((HttpStatusCode)422);
        (await Body(wrong)).GetProperty("detail").GetString().Should().Be("Choose a connected Microsoft account.");

        var created = await http.PostAsJsonAsync(url, new { kind = "outlook", config = new { accountId = outlook } });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var config = (await Body(created)).GetProperty("config");
        config.GetProperty("accountId").GetString().Should().Be(outlook.ToString());
        config.GetProperty("folder").GetString().Should().Be("Inbox");
        config.GetProperty("fromFilter").GetString().Should().BeEmpty();
        config.GetProperty("subjectFilter").GetString().Should().BeEmpty();

        var inUse = await http.DeleteAsync($"/api/linked-accounts/{outlook}");
        inUse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await inUse.Content.ReadAsStringAsync()).Should().Contain("account_in_use");
    }
}
