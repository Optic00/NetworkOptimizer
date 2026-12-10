using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Licensing;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// Deploys and removes against a scripted gateway: a failed step must stop the next one and must not
/// record the tweak as deployed or removed.
/// </summary>
public class PerfTweaksDatabaseDeployTests : IDisposable
{
    private readonly string _dir;
    private readonly SiteDbContextFactory _factory;
    private readonly SiteContextService _siteContext;
    private readonly List<string> _commands = new();
    private readonly NetworkOptimizer.Web.Services.Firmware.RolloutSuppressionRegistry _suppression = new();

    public PerfTweaksDatabaseDeployTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "no-perftweaks-db-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var paths = new SiteDatabasePaths(Path.Combine(_dir, "network_optimizer.db"));
        _factory = new SiteDbContextFactory(paths);
        _siteContext = new SiteContextService(new HttpContextAccessor(), paths);
        using var db = _factory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);
        db.Database.MigrateFromTemplate();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp dir; a leftover is harmless */ }
        GC.SuppressFinalize(this);
    }

    // A UCG-Fiber on Network 11 in PostgreSQL mode with MongoDB on SSD still deployed.
    private const string PostgresProbe = """
        ---UDM_BOOT_CHECK---
        installed
        ---GATEWAY_MODEL---
        UCGF
        ---FIRMWARE_VERSION---
        6.0.10
        ---SSD_VOLUME---
        /volume/00000000-0000-0000-0000-000000000001
        ---MONGO_BOOT_SCRIPT---
        exists
        ---MONGO_MOUNTPOINT---
        mounted
        ---NETWORK_VERSION---
        11.0.81-37038-1
        ---UNIFI_ACTIVE---
        active
        ---DB_MODE---
        postgresql
        ---PG_APPS_UNIT---
        active
        ---PG_NETWORK_TABLES---
        114
        ---PG_OTHER_DBS---
        0
        ---PG_BOOT_SCRIPT---
        missing
        ---PG_FINDMNT---
        N/A
        ---PG_MARKER---
        missing
        """;

    // A MongoDB-mode gateway with MongoDB on SSD deployed.
    private const string MongoProbe = """
        ---UDM_BOOT_CHECK---
        installed
        ---GATEWAY_MODEL---
        UCGF
        ---SSD_VOLUME---
        /volume1
        ---MONGO_BOOT_SCRIPT---
        exists
        ---MONGO_MOUNTPOINT---
        mounted
        ---NETWORK_VERSION---
        10.0.162
        """;

    private PerfTweaksDeploymentService Build(Func<string, (bool, string)> gateway)
    {
        var ssh = new Mock<IGatewaySshService>();
        ssh.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string c, TimeSpan? _, CancellationToken _) =>
            {
                _commands.Add(c);
                return gateway(c);
            });
        var license = new LicenseStateService(
            Mock.Of<IDbContextFactory<NetworkOptimizerDbContext>>(), TimeProvider.System,
            NullLogger<LicenseStateService>.Instance);
        return new PerfTweaksDeploymentService(
            NullLogger<PerfTweaksDeploymentService>.Instance, ssh.Object, _factory, _siteContext, null!, license, _suppression);
    }

    private async Task<List<PerfTweakSetting>> SettingsAsync()
    {
        await using var db = _factory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);
        return await db.PerfTweakSettings.ToListAsync();
    }

    private async Task SeedSettingAsync(string tweakId)
    {
        await using var db = _factory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);
        db.PerfTweakSettings.Add(new PerfTweakSetting { TweakId = tweakId });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Deploy_DecommissionError_StopsBefore08()
    {
        var service = Build(c =>
            c.Contains("---UDM_BOOT_CHECK---") ? (true, PostgresProbe)
            : c.Contains("mongodb-ssd-decommission.sh --decommission") ? (false, "RESULT=error mode=decommission step=4 reason=\"umount failed (busy?).\"")
            : (true, "deployed"));

        var (success, message, _) = await service.DeployTweakAsync("postgresql-ssd");

        success.Should().BeFalse();
        message.Should().Contain("step 4");
        // The status probe names 08 too, so look for the write and the run specifically.
        _commands.Should().NotContain(c => c.Contains("> /data/on_boot.d/08-") || c.StartsWith("/data/on_boot.d/08-"));
        (await SettingsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Deploy_MutesSiteAlertsWhileNetworkIsStopped()
    {
        var service = Build(c =>
            c.Contains("---UDM_BOOT_CHECK---") ? (true, PostgresProbe)
            : c.Contains("mongodb-ssd-decommission.sh --decommission")
                ? (_suppression.IsSiteActiveRollout(_siteContext.Slug, DateTime.UtcNow)
                    ? (false, "RESULT=error mode=decommission step=3 reason=\"stop\"")
                    : (false, "alerts were not muted"))
            : (true, "deployed"));

        var (_, message, _) = await service.DeployTweakAsync("postgresql-ssd");

        message.Should().Contain("step 3");
    }

    [Fact]
    public async Task Deploy_RefusedBeforeAnyStop_DoesNotMuteAlerts()
    {
        var service = Build(c => c.Contains("---UDM_BOOT_CHECK---")
            ? (true, PostgresProbe.Replace("---PG_OTHER_DBS---", "---PG_OTHER_DBS---\n2\n---IGNORED---"))
            : (true, "deployed"));

        var (success, _, _) = await service.DeployTweakAsync("postgresql-ssd");

        success.Should().BeFalse();
        _suppression.IsSiteActiveRollout(_siteContext.Slug, DateTime.UtcNow).Should().BeFalse();
    }

    [Fact]
    public async Task Deploy_08NonzeroExit_FailsAndPersistsNoState()
    {
        var service = Build(c =>
            c.Contains("---UDM_BOOT_CHECK---") ? (true, PostgresProbe)
            : c.Contains("mongodb-ssd-decommission.sh --decommission") ? (true, "RESULT=ok mode=decommission copied=ssd bytes=10 unclean=0 cleanup=done noop=0")
            : c.StartsWith("/data/on_boot.d/08-postgresql-ssd-offload.sh") ? (false, "ERROR: PostgreSQL on SSD failed readiness or identity checks.")
            : (true, "deployed"));

        var (success, message, _) = await service.DeployTweakAsync("postgresql-ssd");

        success.Should().BeFalse();
        message.Should().Contain("readiness");
        _commands.Should().NotContain(c => c.StartsWith("/data/on_boot.d/09-postgresql-ssd-backup.sh"));
        (await SettingsAsync()).Should().NotContain(s => s.TweakId == "postgresql-ssd");
    }

    [Fact]
    public async Task RemoveMongo_ResultError_FailsAndKeepsTheSettingRow()
    {
        await SeedSettingAsync("mongodb-ssd");
        var service = Build(c =>
            c.Contains("mongodb-ssd-decommission.sh --remove") ? (false, "RESULT=error mode=remove step=3 reason=\"mongod still running after 30s. Not touching MongoDB data.\"")
            : c.Contains("---UDM_BOOT_CHECK---") ? (true, MongoProbe)
            : (true, "deployed"));

        var (success, message) = await service.RemoveTweakAsync("mongodb-ssd");

        success.Should().BeFalse();
        message.Should().Contain("step 3");
        (await SettingsAsync()).Should().Contain(s => s.TweakId == "mongodb-ssd");
    }

    [Fact]
    public async Task DeployMongo_OffloadNonzeroExit_FailsAndPersistsNoState()
    {
        var service = Build(c => c.StartsWith("/data/on_boot.d/06-mongodb-ssd-offload.sh")
            ? (false, "ERROR: Bind mount failed. Controller will use eMMC.")
            : (true, "deployed"));

        var (success, message, _) = await service.DeployTweakAsync("mongodb-ssd");

        success.Should().BeFalse();
        message.Should().Contain("Bind mount failed");
        _commands.Should().NotContain(c => c.StartsWith("/data/on_boot.d/07-mongodb-ssd-backup.sh"));
        (await SettingsAsync()).Should().NotContain(s => s.TweakId == "mongodb-ssd");
    }

    [Fact]
    public async Task DeployMongo_OffloadSkipsWithoutABind_FailsAndPersistsNoState()
    {
        var service = Build(c =>
            c.Contains("---UDM_BOOT_CHECK---") ? (true, MongoProbe.Replace("---MONGO_MOUNTPOINT---\nmounted", "---MONGO_MOUNTPOINT---\nnot-mounted"))
            : c.StartsWith("/data/on_boot.d/06-mongodb-ssd-offload.sh") ? (true, "WARNING: No SSD mount found after 60s. Falling back to eMMC.")
            : (true, "deployed"));

        var (success, message, _) = await service.DeployTweakAsync("mongodb-ssd");

        success.Should().BeFalse();
        message.Should().Contain("not bind-mounted").And.Contain("No SSD mount");
        _commands.Should().NotContain(c => c.StartsWith("/data/on_boot.d/07-mongodb-ssd-backup.sh"));
        (await SettingsAsync()).Should().NotContain(s => s.TweakId == "mongodb-ssd");
    }

    [Fact]
    public async Task DeployMongo_BackupCompanionFails_DeploysWithAWarning()
    {
        var service = Build(c =>
            c.Contains("---UDM_BOOT_CHECK---") ? (true, MongoProbe)
            : c.StartsWith("/data/on_boot.d/07-mongodb-ssd-backup.sh") ? (false, "ERROR: mongodump failed")
            : c.StartsWith("test -f") ? (true, "verified")
            : (true, "deployed"));

        var (success, message, _) = await service.DeployTweakAsync("mongodb-ssd");

        success.Should().BeTrue();
        message.Should().StartWith("Deployed with warnings:").And.Contain("mongodump failed");
        (await SettingsAsync()).Should().Contain(s => s.TweakId == "mongodb-ssd");
    }

    [Fact]
    public async Task RemoveJournald_StepFails_FailsAndKeepsTheSettingRow()
    {
        await SeedSettingAsync("journald-volatile");
        var service = Build(_ => (false, "Job for syslog-ng.service failed."));

        var (success, message) = await service.RemoveTweakAsync("journald-volatile");

        success.Should().BeFalse();
        message.Should().Contain("syslog-ng.service failed");
        var cmd = _commands.Single();
        cmd.Should().NotContain("2>/dev/null");
        // Every step gates the next; the boot script goes only after the last restart.
        cmd.Should().Contain("systemctl restart systemd-journald && sed -i")
            .And.EndWith("systemctl restart syslog-ng && rm -f /data/on_boot.d/10-journald-volatile.sh; } 2>&1 && echo 'removed'");
        (await SettingsAsync()).Should().Contain(s => s.TweakId == "journald-volatile");
    }

    [Fact]
    public async Task RemoveFan_ResetFails_AsksForARebootAndKeepsTheLog()
    {
        await SeedSettingAsync("fan-control");
        var service = Build(_ => (true, "Traceback (most recent call last):\nremoved_needs_reboot"));

        var (success, message) = await service.RemoveTweakAsync("fan-control", new PerfTweaksStatus { GatewayModel = "UCG-Fiber" });

        success.Should().BeTrue();
        message.Should().Contain("Reboot your gateway");
        // The log goes only after the reset and the restart both succeeded.
        _commands.Single().Should().EndWith(
            "; } 2>&1 && { rm -f /var/log/fan-control-tuning.log; echo 'removed'; } || echo 'removed_needs_reboot'; }");
        (await SettingsAsync()).Should().NotContain(s => s.TweakId == "fan-control");
    }

    [Fact]
    public async Task RemovePostgres_RevertChecksSpaceBeforeTheStopAndKeeps08WhileTheMarkerIsSet()
    {
        await SeedSettingAsync("postgresql-ssd");
        var service = Build(c => c.Contains("postgresql-ssd-revert.sh 2>&1")
            ? (true, "Reverted; previous eMMC data retained at /data/postgresql/14/apps/data.pre-revert-1.\nremoved")
            : (true, "deployed"));

        var (success, message) = await service.RemoveTweakAsync("postgresql-ssd");

        success.Should().BeTrue();
        message.Should().Be("Removed. Reverted; previous eMMC data retained at /data/postgresql/14/apps/data.pre-revert-1.");
        var write = _commands.First(c => c.Contains("base64 -d >") && c.Contains("postgresql-ssd-revert.sh"));
        var b64 = write.Split('\'')[1];
        var script = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        var spaceCheck = script.IndexOf("Not enough eMMC space", StringComparison.Ordinal);
        var stop = script.IndexOf("systemctl stop unifi.service", StringComparison.Ordinal);
        var markerGone = script.IndexOf("rm -f \"$MARKER\"", StringComparison.Ordinal);
        var retire = script.IndexOf("retire_hooks\nsystemctl start postgresql", StringComparison.Ordinal);
        spaceCheck.Should().BePositive().And.BeLessThan(stop);
        markerGone.Should().BePositive().And.BeLessThan(retire);
        // 08 moves only in retire_hooks, defined before the first step and called once the marker is gone.
        var moves08 = System.Text.RegularExpressions.Regex.Matches(script, "mv /data/on_boot.d/08-postgresql-ssd-offload.sh");
        moves08.Should().ContainSingle().Which.Index.Should().BeLessThan(script.IndexOf("# 08 never migrated", StringComparison.Ordinal));
        (await SettingsAsync()).Should().NotContain(s => s.TweakId == "postgresql-ssd");
    }
}
