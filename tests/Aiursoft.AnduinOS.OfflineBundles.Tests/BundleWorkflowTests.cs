using System.Formats.Tar;
using System.IO.Compression;
using Aiursoft.AnduinOS.OfflineBundles.Core.Models;
using Aiursoft.AnduinOS.OfflineBundles.Core.Services;

namespace Aiursoft.AnduinOS.OfflineBundles.Tests;

[TestClass]
public class BundleWorkflowTests
{
    private BundleFixture _fixture = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _fixture = new BundleFixture();
        await _fixture.InitializeAsync();
    }

    [TestCleanup]
    public void Cleanup() => _fixture.Dispose();

    [TestMethod]
    public async Task OneBundlePlansOldIntermediateAndCurrentWithoutHostMutation()
    {
        var hostStatus = await BundleJson.HashAsync("/var/lib/dpkg/status");
        var result = await BuildAsync();
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        Assert.AreEqual("2.0.5", verified.Manifest.TargetVersion);
        Assert.HasCount(3, verified.Manifest.Packages);
        foreach (var baseline in _fixture.Profile.Baselines)
        {
            var before = await BundleJson.HashAsync(baseline.StatusFile);
            var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
            Assert.AreEqual("update-available", preview.State);
            Assert.IsEmpty(preview.Blockers);
            Assert.AreEqual(before, await BundleJson.HashAsync(baseline.StatusFile));
        }
        var current = _fixture.CreateBaseline("current", "2.0.5", "2.0.5-1", "5");
        var repeated = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, current.StatusFile, current.OsReleaseFile);
        Assert.AreEqual("already-installed", repeated.State, BundleJson.Write(repeated));
        Assert.AreEqual(hostStatus, await BundleJson.HashAsync("/var/lib/dpkg/status"));
    }

    [TestMethod]
    public async Task BuildsFromAnAuthenticatedSha512OnlyPackageIndex()
    {
        await _fixture.PublishRepositoryAsync(sha512Only: true);
        var result = await BuildAsync();
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        Assert.AreEqual("2.0.5", verified.Manifest.TargetVersion);
        Assert.HasCount(3, verified.Manifest.Packages);
    }

    [TestMethod]
    [DataRow("amd64")]
    [DataRow("arm64")]
    public async Task TargetArchitectureIsUsedForBuildAndOfflineResolution(string architecture)
    {
        var hostStatus = await BundleJson.HashAsync("/var/lib/dpkg/status");
        await _fixture.AddPackageAsync("native-component", "2", architecture: architecture);
        await _fixture.PublishRepositoryAsync();
        var original = _fixture.CreateBaseline("native-original", "2.0.1", "2.0.1-1", "1",
            BundleFixture.Status("native-component", "1").Replace("Architecture: all", $"Architecture: {architecture}"));
        var profile = _fixture.Profile with { Architecture = architecture, Baselines = [original] };
        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing);
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        Assert.AreEqual(architecture, verified.Manifest.Architecture);
        Assert.IsTrue(verified.Manifest.Packages.Any(package =>
            package.Identity.Name == "native-component" && package.Identity.Architecture == architecture));
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring,
            original.StatusFile, original.OsReleaseFile);
        Assert.AreEqual("update-available", preview.State, BundleJson.Write(preview));
        Assert.IsEmpty(preview.Blockers);
        Assert.IsTrue(preview.Stages.SelectMany(stage => stage.Changes).Any(change =>
            change.Name == "native-component" && change.After == "2" && change.Architecture == architecture));
        Assert.AreEqual(hostStatus, await BundleJson.HashAsync("/var/lib/dpkg/status"));
    }

    [TestMethod]
    public async Task OriginalOnlyBuildSupportsUnlistedIntermediateAndSameVersionUpdates()
    {
        var original = _fixture.Profile.Baselines[0];
        var profile = _fixture.Profile with { Baselines = [original] };
        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing);
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        Assert.HasCount(1, verified.Manifest.Baselines);
        Assert.AreEqual("2.0.0", verified.Manifest.Baselines[0].SystemVersion);

        // These synthetic client states are never inputs to the builder.
        for (var minor = 1; minor <= 5; minor++)
        {
            var coreVersion = minor == 5 ? "2.0.5-0" : $"2.0.{minor}-1";
            var client = _fixture.CreateBaseline($"unlisted-{minor}", $"2.0.{minor}", coreVersion, "3");
            var before = await BundleJson.HashAsync(client.StatusFile);
            var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, client.StatusFile, client.OsReleaseFile);
            Assert.AreEqual("update-available", preview.State, BundleJson.Write(preview));
            Assert.IsEmpty(preview.Blockers);
            Assert.IsTrue(preview.Stages.SelectMany(stage => stage.Changes)
                .Any(change => change.Name == "base-library" && change.After == "5"));
            Assert.AreEqual(before, await BundleJson.HashAsync(client.StatusFile));
        }

        var current = _fixture.CreateBaseline("unlisted-current", "2.0.5", "2.0.5-1", "5");
        var repeated = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, current.StatusFile, current.OsReleaseFile);
        Assert.AreEqual("already-installed", repeated.State, BundleJson.Write(repeated));
        Assert.IsEmpty(repeated.Blockers);
        Assert.IsTrue(repeated.Stages.All(stage => stage.Changes.Count == 0));
    }

    [TestMethod]
    [DataRow("amd64")]
    [DataRow("arm64")]
    public async Task DesktopCoverageUpdatesLaterPreinstalledDependenciesWithoutInstallingTheDesktop(string architecture)
    {
        var hostStatus = await BundleJson.HashAsync("/var/lib/dpkg/status");
        await _fixture.AddPackageAsync("later-component", "5", "base-library (= 5)", architecture: architecture);
        await _fixture.AddPackageAsync("desktop-meta", "5", recommends: "later-component");
        await _fixture.PublishRepositoryAsync();
        var original = _fixture.Profile.Baselines[0];
        var profile = _fixture.Profile with { Architecture = architecture, Baselines = [original] };
        var later = _fixture.CreateBaseline("later-desktop", "2.0.5", "2.0.5-0", "3",
            BundleFixture.Status("later-component", "3", "base-library (= 3)")
                .Replace("Architecture: all", $"Architecture: {architecture}"));
        var before = await BundleJson.HashAsync(later.StatusFile);
        var incomplete = await new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing);
        var blocked = await BundlePreview.PreviewAsync(incomplete.File, _fixture.Keyring, later.StatusFile, later.OsReleaseFile);
        Assert.AreEqual("blocked", blocked.State);

        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile with { CoveragePackages = ["desktop-meta"] },
            _fixture.Output, _fixture.Signing);
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        Assert.HasCount(1, verified.Manifest.Baselines);
        Assert.AreEqual("2.0.0", verified.Manifest.Baselines[0].SystemVersion);
        Assert.IsTrue(verified.Manifest.Packages.Any(p => p.Identity.Name == "later-component"));
        Assert.AreEqual(BundleJson.Write(profile.Stages), BundleJson.Write(verified.Manifest.Stages));
        foreach (var client in new[] { original, later })
        {
            var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, client.StatusFile, client.OsReleaseFile);
            Assert.AreEqual("update-available", preview.State, BundleJson.Write(preview));
            Assert.IsEmpty(preview.Blockers);
            var changes = preview.Stages.SelectMany(s => s.Changes).ToList();
            Assert.IsFalse(changes.Any(c => c.Name == "desktop-meta" || c.Action == "remove"));
            Assert.AreEqual(client == later, changes.Any(c => c.Name == "later-component" && c.After == "5"));
        }
        var current = _fixture.CreateBaseline("covered-current", "2.0.5", "2.0.5-1", "5",
            BundleFixture.Status("later-component", "5", "base-library (= 5)")
                .Replace("Architecture: all", $"Architecture: {architecture}"));
        var repeated = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, current.StatusFile, current.OsReleaseFile);
        Assert.AreEqual("already-installed", repeated.State, BundleJson.Write(repeated));
        Assert.AreEqual(before, await BundleJson.HashAsync(later.StatusFile));
        Assert.AreEqual(hostStatus, await BundleJson.HashAsync("/var/lib/dpkg/status"));
    }

    [TestMethod]
    public async Task UnresolvableDesktopCoverageDoesNotPublishAPartialBundle()
    {
        await _fixture.AddPackageAsync("broken-desktop", "1", "missing-component");
        await _fixture.PublishRepositoryAsync();
        await Assert.ThrowsAsync<Exception>(() => new BundleBuilder(_fixture.Signer).BuildAsync(
            _fixture.Profile with { CoveragePackages = ["broken-desktop"] }, _fixture.Output, _fixture.Signing));
        Assert.IsEmpty(Directory.GetFiles(_fixture.Output, "*.atgz"));
    }

    [TestMethod]
    public async Task OldVimConstraintCannotMasqueradeAsCompletedUpdate()
    {
        var result = await BuildAsync();
        var baseline = _fixture.CreateBaseline("user-vim", "2.0.0", "2.0.0-1", "1",
            BundleFixture.Status("vim", "1", "vim-common (= 1)"));
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
        Assert.AreEqual("blocked", preview.State);
        Assert.IsTrue(preview.Blockers.Any(b => b.Contains("vim", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task UserAppsOutsideTheUpdateArePreserved()
    {
        var result = await BuildAsync();
        var baseline = _fixture.CreateBaseline("docker", "2.0.3", "2.0.3-1", "3", BundleFixture.Status("docker-ce", "29.9.3"));
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
        Assert.AreEqual("update-available", preview.State);
        Assert.IsFalse(preview.Stages.SelectMany(s => s.Changes).Any(c => c.Name == "docker-ce"));
    }

    [TestMethod]
    public async Task HoldAndMissingDependenciesAreBlocked()
    {
        var result = await BuildAsync();
        var baseline = _fixture.CreateBaseline("held", "2.0.0", "2.0.0-1", "1", hold: true);
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
        Assert.AreEqual("blocked", preview.State);
        await _fixture.AddPackageAsync("anduinos-core-system", "2.0.6-1", "missing-library (>= 1)", osVersion: "2.0.6");
        await _fixture.PublishRepositoryAsync();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await BuildAsync());
    }

    [TestMethod]
    public async Task RebuildingDoesNotReplaceAnExistingBatch()
    {
        var first = await BuildAsync();
        var second = await BuildAsync();
        Assert.AreEqual(first.BatchId, second.BatchId);
        Assert.AreEqual(first.Content, second.Content);
    }

    [TestMethod]
    public async Task ReviewedSourcePrioritySelectsAnduinOsInsteadOfAHigherUpstreamVersion()
    {
        using var upstream = new BundleFixture();
        await upstream.InitializeAsync();
        await upstream.AddPackageAsync("anduinos-core-system", "99.0.0-1", "base-library (>= 5)", osVersion: "99.0.0");
        await upstream.PublishRepositoryAsync();
        var release = Path.Combine(upstream.Repository, "Release");
        await File.WriteAllTextAsync(release, (await File.ReadAllTextAsync(release))
            .Replace("Origin: Offline Fixture", "Origin: Upstream Fixture", StringComparison.Ordinal));
        await upstream.SignWithGpgAsync(release, Path.Combine(upstream.Repository, "InRelease"), true);
        var profile = _fixture.Profile with { Sources = [.. _fixture.Profile.Sources, .. upstream.Profile.Sources] };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing));
        Assert.IsEmpty(Directory.GetFiles(_fixture.Output, "*.atgz"));

        var preferences = Path.Combine(_fixture.Root, "preferences");
        await File.WriteAllTextAsync(preferences, "Package: *\nPin: release o=Offline Fixture\nPin-Priority: 1001\n");
        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile with { PreferencesFile = preferences }, _fixture.Output, _fixture.Signing);
        Assert.AreEqual("2.0.5", result.TargetVersion);
        Assert.AreEqual(await File.ReadAllTextAsync(preferences), await File.ReadAllTextAsync(Path.Combine(result.File + ".inputs", "preferences")));
        var recorded = ProfileReader.Read(Path.Combine(result.File + ".inputs", "profile.json"));
        Assert.AreEqual(Path.Combine(result.File + ".inputs", "preferences"), recorded.PreferencesFile);
    }

    [TestMethod]
    public async Task ExternalInputsKeepProfilesPortableAndPreserveDefaultPathResolution()
    {
        var profiles = Path.Combine(_fixture.Root, "profiles");
        Directory.CreateDirectory(profiles);
        var preferences = Path.Combine(profiles, "policy");
        await File.WriteAllTextAsync(preferences, "Package: *\nPin: release o=Offline Fixture\nPin-Priority: 1001\n");
        var profile = _fixture.Profile with
        {
            PreferencesFile = "policy",
            Sources = _fixture.Profile.Sources.Select(s => s with { Keyring = Path.GetRelativePath(_fixture.Root, s.Keyring) }).ToList(),
            Baselines = _fixture.Profile.Baselines.Select(b => b with
            {
                StatusFile = Path.GetRelativePath(_fixture.Root, b.StatusFile),
                OsReleaseFile = Path.GetRelativePath(_fixture.Root, b.OsReleaseFile)
            }).ToList()
        };
        var path = Path.Combine(profiles, "build.json");
        await File.WriteAllTextAsync(path, BundleJson.Write(profile));
        Assert.ThrowsExactly<FileNotFoundException>(() => ProfileReader.Read(path));
        var loaded = ProfileReader.Read(path, _fixture.Root);
        Assert.AreEqual(preferences, loaded.PreferencesFile);
        var built = await new BundleBuilder(_fixture.Signer).BuildAsync(loaded, _fixture.Output, _fixture.Signing);
        Assert.AreEqual("2.0.5", built.TargetVersion);
        await File.WriteAllTextAsync(path, BundleJson.Write(_fixture.Profile));
        Assert.AreEqual(_fixture.Keyring, ProfileReader.Read(path).Sources[0].Keyring);
    }

    [TestMethod]
    public async Task MissingUpstreamPayloadDoesNotReplaceThePreviousBundle()
    {
        var first = await BuildAsync();
        await _fixture.AddPackageAsync("base-library", "6");
        await _fixture.PublishRepositoryAsync();
        File.Delete(Path.Combine(_fixture.Repository, "base-library_6_all.deb"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await BuildAsync());
        Assert.HasCount(1, Directory.GetFiles(_fixture.Output, "*.atgz"));
        Assert.AreEqual(first.Content.Sha256, await BundleJson.HashAsync(first.File));
        await BundleArchive.VerifyAsync(first.File, _fixture.Keyring);
    }

    [TestMethod]
    public async Task SameOsVersionWithNewPackageUpdatesIsANewBatch()
    {
        var first = await BuildAsync();
        await _fixture.AddPackageAsync("base-library", "6");
        await _fixture.PublishRepositoryAsync();
        var second = await BuildAsync();
        Assert.AreEqual(first.TargetVersion, second.TargetVersion);
        Assert.AreNotEqual(first.BatchId, second.BatchId);
        var current = _fixture.CreateBaseline("patched", "2.0.5", "2.0.5-1", "5");
        var preview = await BundlePreview.PreviewAsync(second.File, _fixture.Keyring, current.StatusFile, current.OsReleaseFile);
        Assert.AreEqual("update-available", preview.State);
    }

    [TestMethod]
    public async Task InvalidSignatureAndCorruptPayloadAreRejected()
    {
        var result = await BuildAsync();
        var signature = await RewriteAsync(result.File, "bad-signature.atgz", "manifest.asc", bytes =>
        {
            bytes[bytes.Length / 2] ^= 1;
            return bytes;
        });
        await Assert.ThrowsAsync<Exception>(() => BundleArchive.VerifyAsync(signature, _fixture.Keyring));
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        var corrupt = await RewriteAsync(result.File, "corrupt.atgz", verified.Manifest.Packages[0].Path,
            bytes => { bytes[^1] ^= 1; return bytes; });
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(corrupt, _fixture.Keyring));
    }

    [TestMethod]
    public async Task MissingPayloadAndDuplicateEntryAreRejected()
    {
        var result = await BuildAsync();
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring);
        var missing = await RewriteAsync(result.File, "missing.atgz", verified.Manifest.Packages[0].Path, _ => null);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(missing, _fixture.Keyring));
        var duplicate = await RewriteAsync(result.File, "duplicate.atgz", "manifest.asc", bytes => bytes, duplicate: true);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(duplicate, _fixture.Keyring));
    }

    [TestMethod]
    public async Task SignedUnknownCapabilityAndPathTraversalAreRejected()
    {
        var result = await BuildAsync();
        var directory = Path.Combine(_fixture.Root, "resign");
        var original = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring, directory);
        var manifest = original.Manifest with { RequiredFeatures = ["apt-repository-v1", "unknown-required-capability"] };
        var path = Path.Combine(directory, "manifest.json");
        await File.WriteAllTextAsync(path, BundleJson.Write(manifest));
        await _fixture.Signer.SignAsync(_fixture.KeyId, path, Path.Combine(directory, "manifest.asc"), false, default);
        var output = Path.Combine(_fixture.Root, "future.atgz");
        await BundleArchive.WriteAsync(directory, output, manifest, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(output, _fixture.Keyring));
        var traversal = await RewriteAsync(result.File, "traversal.atgz", "manifest.asc", bytes => bytes, extraPath: "../escape");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(traversal, _fixture.Keyring));
        Assert.IsFalse(File.Exists(Path.Combine(_fixture.Root, "escape")));
    }

    [TestMethod]
    public async Task WrongSuiteAndForeignArchitectureAreRejectedBeforeUpdating()
    {
        var result = await BuildAsync();
        var baseline = _fixture.CreateBaseline("wrong", "2.0.0", "2.0.0-1", "1");
        await File.AppendAllTextAsync(baseline.StatusFile, BundleFixture.Status("other-arch", "1").Replace("Architecture: all", "Architecture: arm64"));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile));
        await File.WriteAllTextAsync(baseline.OsReleaseFile, "ID=anduinos\nVERSION_ID=2.0.0\nUBUNTU_CODENAME=stonking\n");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile));
    }

    private Task<BuildResult> BuildAsync() => new BundleBuilder(_fixture.Signer).BuildAsync(_fixture.Profile, _fixture.Output, _fixture.Signing);

    [TestMethod]
    public async Task OlderOsBundleDoesNotTouchANewerSystem()
    {
        var result = await BuildAsync();
        var baseline = _fixture.CreateBaseline("future-os", "2.0.6", "2.0.6-1", "6");
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
        Assert.AreEqual("blocked", preview.State);
        Assert.IsEmpty(preview.Stages);
        Assert.IsTrue(preview.Blockers.Any(b => b.Contains("downgrade refused", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task UnexpectedRemovalIsBlockedAndNewerUserPackagesAreNotDowngraded()
    {
        await _fixture.AddPackageAsync("replacement", "1", conflicts: "user-app");
        await _fixture.PublishRepositoryAsync();
        var profile = _fixture.Profile with
        {
            Stages = [new UpdateStage { Operation = "install", Packages = ["replacement"] }, new UpdateStage { Operation = "dist-upgrade" }]
        };
        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing);
        var blocked = _fixture.CreateBaseline("conflict", "2.0.0", "2.0.0-1", "1", BundleFixture.Status("user-app", "1"));
        var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, blocked.StatusFile, blocked.OsReleaseFile);
        Assert.AreEqual("blocked", preview.State);
        Assert.IsTrue(preview.Blockers.Any(b => b.Contains("Unapproved package removal: user-app", StringComparison.Ordinal)));
        var newer = _fixture.CreateBaseline("newer", "2.0.0", "2.0.0-1", "6");
        var preserved = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, newer.StatusFile, newer.OsReleaseFile);
        Assert.AreEqual("update-available", preserved.State);
        Assert.IsFalse(preserved.Stages.SelectMany(s => s.Changes).Any(c => c.Name == "base-library"));
    }

    [TestMethod]
    public async Task AuthenticatedButContradictoryIndexIsRejected()
    {
        var result = await BuildAsync();
        var directory = Path.Combine(_fixture.Root, "contradictory");
        var original = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring, directory);
        var packages = original.Manifest.Packages.ToList();
        packages[0] = packages[0] with { Identity = packages[0].Identity with { Version = "99" } };
        var manifest = original.Manifest with { Packages = packages, RequiredInstalledTargets = packages.Select(p => p.Identity).ToList() };
        var file = await ResignAsync(directory, manifest, "contradictory.atgz");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(file, _fixture.Keyring));
    }

    [TestMethod]
    public async Task RepositorySignatureIsCheckedEvenWithAValidOuterSignature()
    {
        var result = await BuildAsync();
        var directory = Path.Combine(_fixture.Root, "repository-signature");
        var original = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring, directory);
        var signature = Path.Combine(directory, "repository/Release.gpg");
        await File.WriteAllTextAsync(signature, "invalid repository signature");
        var files = new SortedDictionary<string, FileDigest>(original.Manifest.Files, StringComparer.Ordinal)
        {
            ["repository/Release.gpg"] = new(new FileInfo(signature).Length, await BundleJson.HashAsync(signature))
        };
        var file = await ResignAsync(directory, original.Manifest with { Files = files }, "repository-signature.atgz");
        await Assert.ThrowsAsync<Exception>(() => BundleArchive.VerifyAsync(file, _fixture.Keyring));
    }

    [TestMethod]
    public async Task BootstrapIncludesUpdaterDependenciesAndRemainsAnAuthenticatedBoundary()
    {
        await _fixture.AddPackageAsync("anduinos-offline-updater", "2.1.0-2", "bootstrap-library (>= 2)");
        await _fixture.AddPackageAsync("bootstrap-library", "2");
        await _fixture.PublishRepositoryAsync();
        var plain = await BuildAsync();
        var profile = _fixture.Profile with { Bootstrap = new UpdaterBootstrap { MinimumVersion = "2.1.0-2" } };
        var result = await new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing);
        var root = Path.Combine(_fixture.Root, "bootstrap-extracted");
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring, root);
        Assert.AreNotEqual(plain.BatchId, result.BatchId);
        Assert.Contains("updater-bootstrap-v1", verified.Manifest.RequiredFeatures);
        Assert.IsTrue(verified.Manifest.Packages.Any(p => p.Identity.Name == "bootstrap-library"));
        foreach (var baseline in profile.Baselines)
        {
            var preview = await BundlePreview.PreviewAsync(result.File, _fixture.Keyring, baseline.StatusFile, baseline.OsReleaseFile);
            Assert.IsEmpty(preview.Blockers);
            Assert.IsTrue(preview.Stages[0].Changes.Any(c => c.Name == "anduinos-offline-updater"));
        }
        var future = verified.Manifest with { RequiredInstallerFeatures = ["future-installer-v2"] };
        var futureFile = await ResignAsync(root, future, "future-installer.atgz");
        await BundleArchive.VerifyAsync(futureFile, _fixture.Keyring);
        var b = profile.Baselines[0];
        var rejected = await BundlePreview.PreviewAsync(futureFile, _fixture.Keyring, b.StatusFile, b.OsReleaseFile);
        Assert.AreEqual("blocked", rejected.State);
        Assert.IsEmpty(rejected.Stages);
        var invalid = verified.Manifest with { Bootstrap = new UpdaterBootstrap { MinimumVersion = "99" } };
        var invalidFile = await ResignAsync(root, invalid, "too-old-updater.atgz");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => BundleArchive.VerifyAsync(invalidFile, _fixture.Keyring));
        Assert.ThrowsExactly<InvalidDataException>(() => BundleArchive.ValidateManifest(verified.Manifest with
        {
            Bootstrap = new UpdaterBootstrap { Package = "arbitrary-command", MinimumVersion = "1" }
        }));
        // Explicit opt-in exports real builder output for cross-language acceptance,
        // never keys or artifacts to the source tree or normal CI output.
        if (Environment.GetEnvironmentVariable("OFFLINE_CONTRACT_EXPORT") is { Length: > 0 } export)
        {
            Directory.CreateDirectory(export);
            foreach (var (file, name) in new[] { (plain.File, "legacy.atgz"), (result.File, "bootstrap.atgz"),
                         (futureFile, "future.atgz"), (invalidFile, "invalid-minimum.atgz"), (_fixture.Keyring, "trusted.gpg"),
                         (b.StatusFile, "baseline.status"), (b.OsReleaseFile, "baseline.os-release") })
            {
                File.Copy(file, Path.Combine(export, name), overwrite: true);
            }
        }
    }

    [TestMethod]
    public async Task BootstrapCannotUseTheSystemPlansRemovalExceptions()
    {
        await _fixture.AddPackageAsync("anduinos-offline-updater", "2.1.0-2", conflicts: "user-editor");
        await _fixture.PublishRepositoryAsync();
        var baseline = _fixture.CreateBaseline("user-editor", "2.0.0", "2.0.0-1", "1",
            BundleFixture.Status("user-editor", "1"));
        var profile = _fixture.Profile with
        {
            Bootstrap = new UpdaterBootstrap { MinimumVersion = "2.1.0-2" },
            Baselines = [baseline], AllowedRemovals = ["user-editor"]
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            new BundleBuilder(_fixture.Signer).BuildAsync(profile, _fixture.Output, _fixture.Signing));
    }

    [TestMethod]
    public async Task BundleIncludesSignedOpenSourceNoticeAndRemainsCompatibleWithLegacyManifests()
    {
        var result = await BuildAsync();
        var extracted = Path.Combine(_fixture.Root, "oss-notice-extracted");
        var verified = await BundleArchive.VerifyAsync(result.File, _fixture.Keyring, extracted);
        Assert.AreEqual(BundleBuilder.DefaultOpenSourceNotice, verified.Manifest.OpenSourceNotice);
        Assert.Contains("https://github.com/AiursoftWeb/AnduinOS-2/blob/master/OSS.md", verified.Manifest.OpenSourceNotice!, StringComparison.Ordinal);
        Assert.Contains("https://github.com/AiursoftWeb/AnduinOS-Packages", verified.Manifest.OpenSourceNotice!, StringComparison.Ordinal);
        Assert.Contains("leadership@aiursoft.com", verified.Manifest.OpenSourceNotice!, StringComparison.Ordinal);
        var releaseText = await File.ReadAllTextAsync(Path.Combine(extracted, "repository/Release"));
        var inReleaseText = await File.ReadAllTextAsync(Path.Combine(extracted, "repository/InRelease"));
        Assert.Contains("https://github.com/AiursoftWeb/AnduinOS-2/blob/master/OSS.md", releaseText, StringComparison.Ordinal);
        Assert.Contains("https://github.com/AiursoftWeb/AnduinOS-2/blob/master/OSS.md", inReleaseText, StringComparison.Ordinal);

        // Legacy manifests omitting the optional open_source_notice field remain valid.
        var legacyFile = await ResignAsync(extracted, verified.Manifest with { OpenSourceNotice = null }, "legacy-no-oss-notice.atgz");
        var legacyVerified = await BundleArchive.VerifyAsync(legacyFile, _fixture.Keyring);
        Assert.IsNull(legacyVerified.Manifest.OpenSourceNotice);
    }

    private async Task<string> ResignAsync(string directory, BundleManifest manifest, string name)
    {
        var path = Path.Combine(directory, "manifest.json");
        await File.WriteAllTextAsync(path, BundleJson.Write(manifest));
        await _fixture.Signer.SignAsync(_fixture.KeyId, path, Path.Combine(directory, "manifest.asc"), false, default);
        var output = Path.Combine(_fixture.Root, name);
        await BundleArchive.WriteAsync(directory, output, manifest, default);
        return output;
    }

    private async Task<string> RewriteAsync(string input, string name, string changedPath, Func<byte[], byte[]?> change,
        bool duplicate = false, string? extraPath = null)
    {
        var output = Path.Combine(_fixture.Root, name);
        await using var source = File.OpenRead(input);
        await using var unzip = new GZipStream(source, CompressionMode.Decompress);
        await using var reader = new TarReader(unzip);
        await using var destination = File.Create(output);
        await using var zip = new GZipStream(destination, CompressionLevel.Fastest);
        await using var writer = new TarWriter(zip);
        TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync()) != null)
        {
            using var memory = new MemoryStream();
            await entry.DataStream!.CopyToAsync(memory);
            var bytes = entry.Name == changedPath ? change(memory.ToArray()) : memory.ToArray();
            if (bytes == null) continue;
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(bytes) });
            if (duplicate && entry.Name == changedPath)
            {
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(bytes) });
            }
        }
        if (extraPath != null)
        {
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, extraPath) { DataStream = new MemoryStream([1]) });
        }
        return output;
    }
}
