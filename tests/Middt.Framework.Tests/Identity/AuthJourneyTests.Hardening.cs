using Middt.Identity;
using Middt.Identity.Journeys;

namespace Middt.Framework.Tests.Identity;

public sealed partial class AuthJourneyTests
{
    // ───────────── limits that span journeys, MFA fail closed ─────────────

    [Fact]
    public async Task Wrong_email_codes_are_counted_per_account_across_journeys()
    {
        await using var host = await IdentityTestHost.StartAsync(o => o.MaxEmailCodeFailuresPerAccount = 3);

        // three journeys, one wrong guess each: a per journey limit alone never triggers
        for (var i = 0; i < 3; i++)
        {
            using var attacker = host.NewBrowser();
            var (attackId, attackBinding) = await StartAsync(host, attacker, AuthJourneys.ResetPassword, new AuthJourneyStart { ReturnUrl = "/account/login" });
            await SubmitAsync(host, attackId, attackBinding, "submit-email", new { email = "bob@test.com" });
            var real = LatestCode(host, "bob@test.com");
            var wrong = await SubmitAsync(host, attackId, attackBinding, "submit-code", new { code = real == "000000" ? "111111" : "000000" });
            wrong!.State.Should().NotBe("new-password");
        }

        // the account is now blocked: even the right code of a fresh journey is refused, with the usual answer
        using var browser = host.NewBrowser();
        var (id, binding) = await StartAsync(host, browser, AuthJourneys.ResetPassword, new AuthJourneyStart { ReturnUrl = "/account/login" });
        await SubmitAsync(host, id, binding, "submit-email", new { email = "bob@test.com" });
        var refused = await SubmitAsync(host, id, binding, "submit-code", new { code = LatestCode(host, "bob@test.com") });

        refused!.State.Should().NotBe("new-password");
        refused.Errors.Should().Equal("Doğrulama kodu hatalı veya süresi dolmuş.");
    }

    [Fact]
    public async Task Email_codes_per_account_are_limited_across_journeys()
    {
        await using var host = await IdentityTestHost.StartAsync(o => o.MaxEmailCodesPerAccount = 2);

        for (var i = 0; i < 4; i++)
        {
            using var browser = host.NewBrowser();
            var (id, binding) = await StartAsync(host, browser, AuthJourneys.ResetPassword, new AuthJourneyStart { ReturnUrl = "/account/login" });
            var next = await SubmitAsync(host, id, binding, "submit-email", new { email = "bob@test.com" });
            next!.Errors.Should().BeEmpty("the journey must not reveal that the limit was reached");
        }

        host.Mailbox.Messages.Count(m => m.To == "bob@test.com").Should().Be(2);
    }

    [Fact]
    public async Task Two_factor_account_whose_authenticator_key_is_unreadable_is_not_signed_in_with_the_password_alone()
    {
        await using var host = await IdentityTestHost.StartAsync();
        // The state after a lost Data Protection key ring: the flag is set, the key reads as empty.
        await host.UsersAsync(async u => await u.SetTwoFactorEnabledAsync((await u.FindByNameAsync("alice"))!, true));

        using var browser = host.NewBrowser();
        var (id, binding) = await StartLoginAsync(browser);
        var step = await SubmitAsync(host, id, binding, "submit-credentials", new { userName = "alice", password = IdentityTestHost.AlicePassword });

        step!.State.Should().Be("mfa");
        (await host.JourneysAsync(j => j.CompleteAsync(id, binding, Ct))).Should().BeNull();
    }

    [Fact]
    public void Demo_seeds_are_refused_outside_development()
    {
        var options = new MiddtIdentityOptions();
        options.Seed.Users.Add(new MiddtIdentitySeedUser { UserName = "test@test.com", Password = "test" });
        options.Seed.Users.Add(new MiddtIdentitySeedUser { UserName = "no-password" });
        options.Seed.Clients.Add(new MiddtIdentitySeedClient { ClientId = "web", ClientSecret = "development-only-web-secret" });
        options.Seed.Clients.Add(new MiddtIdentitySeedClient { ClientId = "real", ClientSecret = "c2VjcmV0LWZyb20tdmF1bHQ" });

        var errors = Middt.Identity.Seeding.IdentitySeeder.ProductionSeedErrors(options);

        errors.Should().HaveCount(2);
        errors.Should().Contain(e => e.Contains("'test@test.com'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("'web'", StringComparison.Ordinal));

        options.AllowSeedPasswordsOutsideDevelopment = true;
        Middt.Identity.Seeding.IdentitySeeder.ProductionSeedErrors(options)
            .Should().ContainSingle("placeholder client secrets are never accepted").Which.Should().Contain("'web'");
    }
}
