using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Google.Apis.Auth;
using NUnit.Framework;

namespace Coflnet.Sky.Commands;

public class CommandPoliciesTests
{
    [TestCase("version")]
    [TestCase("getFlips")]
    [TestCase("fullSearch")]
    [TestCase("activeAuctions")]
    [TestCase("flipFilters")]
    public void PublicReadersAreStillAvailableOverHttp(string type) =>
        Assert.DoesNotThrow(() => Server.RequirePublicCommand(type));

    [TestCase("setGoogle")]
    [TestCase("subUpdates")]
    [TestCase("authCon")]
    [TestCase("subscriptions")]
    [TestCase("unsubscribeAll")]
    [TestCase("getCoflOwned")]
    [TestCase("updateConfig")]
    public void SocketAndAccountCommandsCannotUseTheHttpBridgeOrSharedCache(string type)
    {
        Assert.That(Server.IsPublicCommand(type), Is.False);
        var error = Assert.ThrowsAsync<CoflnetException>(
            () => Server.ExecuteWithCacheInternal(new MessageData { Type = type }));
        Assert.That(error.Slug, Is.EqualTo("socket_only"));
    }

    [Test]
    public void TierSpecificFlipsAreExcludedFromTheSharedCache() =>
        Assert.That(new RecentFlipsCommand().Cacheable, Is.False);

    [TestCase(false, "reader@example.test")]
    [TestCase(true, null)]
    public void LinkingRequiresAVerifiedGoogleEmail(bool verified, string email)
    {
        var payload = new GoogleJsonWebSignature.Payload { Email = email, EmailVerified = verified };
        var error = Assert.Throws<CoflnetException>(() => SetGoogleIdCommand.RequireVerifiedEmail(payload));
        Assert.That(error.Slug, Is.EqualTo("unverified_email"));
    }

    [Test]
    public void VerifiedGoogleEmailCanContinueToLinking() =>
        Assert.DoesNotThrow(() => SetGoogleIdCommand.RequireVerifiedEmail(new GoogleJsonWebSignature.Payload
        {
            Email = "reader@example.test",
            EmailVerified = true
        }));

    [Test]
    public void ProtectedSettingsCannotBePublished()
    {
        var error = Assert.Throws<CoflnetException>(
            () => UpdateConfigCommand.SettingsForPublishing(new FlipSettings { BlockExport = true }));
        Assert.That(error.Slug, Is.EqualTo("protected_config"));
    }

    [Test]
    public void MissingSettingsCannotBePublished()
    {
        var error = Assert.Throws<CoflnetException>(() => UpdateConfigCommand.SettingsForPublishing(null));
        Assert.That(error.Slug, Is.EqualTo("settings_not_loaded"));
    }

    [Test]
    public void PersonalSettingsCanBePublishedAsAnIndependentCopy()
    {
        var settings = new FlipSettings { MinProfit = 100 };
        var copy = UpdateConfigCommand.SettingsForPublishing(settings);
        Assert.That(copy, Is.Not.SameAs(settings));
        Assert.That(copy.MinProfit, Is.EqualTo(100));
    }
}
