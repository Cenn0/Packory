using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Packory;
using Xunit;

namespace Packory.Tests;

/// <summary>Offline, credential-free tests for the optional, fail-closed AI policy.</summary>
public sealed class SkillAiFeatureTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "packory-skill-ai-" + Guid.NewGuid().ToString("N"));
    private static SkillAiEndpoint Local => new("local", "ollama", "http://localhost:11434/v1", ["127.0.0.0/8"]);
    private readonly SkillAiDeployment deployment;
    private readonly SkillAiStore store;
    private sealed class DeniedTransport : ISkillAiTransport
    {
        public int Calls { get; private set; }
        public Task<string> SendAsync(SkillAiEndpoint endpoint, string body, string? credential, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("No network call is expected.");
        }
    }
    private sealed class SyntheticTransport(string response) : ISkillAiTransport
    {
        public int Calls { get; private set; }
        public string? Credential { get; private set; }
        public string? Body { get; private set; }
        public Task<string> SendAsync(SkillAiEndpoint endpoint, string body, string? credential, CancellationToken ct)
        {
            Calls++; Body = body; Credential = credential;
            return Task.FromResult(response);
        }
    }

    public SkillAiFeatureTests()
    {
        Directory.CreateDirectory(folder);
        deployment = new SkillAiDeployment { Endpoints = [Local] }.Validate();
        var settings = new Settings { DataDirectory = folder, MetadataProvider = "sqlite" };
        store = new SkillAiStore(settings, deployment, new SkillAiSecrets(deployment));
        store.Initialize();
    }

    [Fact]
    public void AiIsOffByDefaultAndNeverRequiredForApproval()
    {
        var cfg = store.Configuration().Configuration;
        Assert.False(cfg.Enabled);
        Assert.False(cfg.RequireForApproval);
        Assert.True(store.CanApprove("inert", "1.0", new string('a', 64)));
    }

    [Fact]
    public async Task AiCannotReserveBudgetOrCallProviderWithoutWriterLease()
    {
        var cfg = store.Configuration().Configuration with { Enabled = true, EndpointId = Local.Id, Model = "synthetic" };
        store.Save(new(cfg, null, false, "Synthetic opt in"), "synthetic-operator");
        var job = store.Queue(null, Guid.NewGuid().ToString("N"), "synthetic-operator", "Synthetic probe");
        Assert.True(store.Start(job.Id));
        using var lease = new PostgresSingleWriterLease(new Settings { MetadataProvider = "postgresql" });
        var transport = new DeniedTransport();
        var gateway = new SkillAiGateway(deployment, new SkillAiSecrets(deployment), store, transport, lease);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.CompleteAsync(job,
            Guid.NewGuid().ToString("N"), "{\"messages\":[{\"role\":\"user\",\"content\":\"inert\"}]}", CancellationToken.None));
        Assert.Equal(0, transport.Calls);
        Assert.Equal(0, store.Budget().Requests);
        Assert.Equal(0, store.Get(job.Id)!.Requests);
    }

    [Fact]
    public void PolicyChangesHaveOptimisticRevisionAndCancelQueuedJobs()
    {
        var cfg = store.Configuration().Configuration with {
            Enabled = true, EndpointId = Local.Id, Model = "synthetic-model",
            RequireForApproval = true, InputUsdPerMillionTokens = 1m,
            OutputUsdPerMillionTokens = 2m
        };
        var saved = store.Save(new(cfg, null, false, "Operator opt in"), "synthetic-operator");
        Assert.Equal(1L, saved.Configuration.Revision);
        Assert.False(store.CanApprove("inert", "1.0", new string('a', 64)));
        var job = store.Queue(null, Guid.NewGuid().ToString("N"), "synthetic-operator", "Probe model");
        Assert.Equal("QUEUED", job.State);
        Assert.True(store.Start(job.Id));
        Assert.True(store.AdmitRequest(job.Id, Guid.NewGuid().ToString("N"), out var error), error);
        Assert.Equal(1, store.Budget().Requests);
        Assert.Throws<InvalidOperationException>(() =>
            store.Save(new(cfg, null, false, "Stale update"), "synthetic-operator"));
        var disabled = store.Save(new(saved.Configuration with {
            Enabled = false, RequireForApproval = false
        }, null, false, "Operator disables model"), "synthetic-operator");
        Assert.Equal(2L, disabled.Configuration.Revision);
        Assert.Equal("CANCELLED", store.Get(job.Id)!.State);
        Assert.False(store.Start(job.Id));
        Assert.True(store.CanApprove("inert", "1.0", new string('a', 64)));
        Assert.Contains(store.History(), _ => true);
    }

    [Fact]
    public void ProviderRequestNeverAcceptsToolsOrExternalModelOverride()
    {
        var cfg = new SkillAiConfiguration { EndpointId = "local", Model = "approved-model" };
        var raw = "{\"model\":\"malicious-model\",\"messages\":[{\"role\":\"user\",\"content\":\"untrusted skill text\"}]}";
        var validated = JsonNode.Parse(SkillAiGateway.ValidateRequest(raw, cfg, Local))!;
        Assert.Equal("approved-model", validated["model"]!.GetValue<string>());
        Assert.False(validated["stream"]!.GetValue<bool>());
        Assert.Equal(4096, validated["max_tokens"]!.GetValue<int>());
        var injection = "{\"messages\":[{\"role\":\"user\",\"content\":\"inert\"}],\"tool_choice\":\"required\",\"tools\":[{\"type\":\"web_search\"}]}";
        Assert.Throws<InvalidDataException>(() => SkillAiGateway.ValidateRequest(injection, cfg, Local));
        Assert.Throws<InvalidDataException>(() => SkillAiGateway.ValidateRequest(
            "{\"model\":\"a\",\"model\":\"b\",\"messages\":[{\"role\":\"user\",\"content\":\"inert\"}]}", cfg, Local));
    }

    [Fact]
    public void NetworkPolicyRejectsMetadataAndPrivateDestinationsUnlessExplicitlyAllowlisted()
    {
        var cloud = new SkillAiEndpoint("cloud", "openai", "https://api.openai.com/v1");
        foreach (var value in new[] { "169.254.169.254", "127.0.0.1", "10.0.0.1", "192.168.1.1", "::1" })
            Assert.False(SkillAiTransport.AddressAllowed(cloud, IPAddress.Parse(value)), value);
        Assert.True(SkillAiTransport.AddressAllowed(Local, IPAddress.Loopback));
        Assert.False(SkillAiTransport.AddressAllowed(Local, IPAddress.Parse("169.254.169.254")));
        Assert.False(SkillAiTransport.AddressAllowed(Local, IPAddress.Parse("1.1.1.1")),
            "Local model transports must never connect to a public provider IP without explicit external profile/consent.");
        Assert.True(SkillAiTransport.AddressAllowed(cloud, IPAddress.Parse("1.1.1.1")));
        Assert.Throws<InvalidDataException>(() =>
            new SkillAiDeployment { Endpoints = [new("unsafe", "openai", "http://169.254.169.254")] }.Validate());
    }

    [Fact]
    public void SecretsAreBoundToEndpointAndCannotBeReadWithWrongContext()
    {
        var ring = Path.Combine(folder, "synthetic-ring.json");
        File.WriteAllText(ring, JsonSerializer.Serialize(new {
            active = "k1", keys = new Dictionary<string, string> { ["k1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        var crypt = new SkillAiSecrets(new SkillAiDeployment { KeyRingFile = ring });
        var encrypted = crypt.Protect("synthetic-not-a-real-secret", "one");
        Assert.DoesNotContain("synthetic-not-a-real-secret", encrypted);
        Assert.Equal("synthetic-not-a-real-secret", crypt.Unprotect(encrypted, "one"));
        Assert.ThrowsAny<CryptographicException>(() => crypt.Unprotect(encrypted, "two"));
    }

    [Fact]
    public async Task SavingOpenAiConfigurationPersistsEncryptedCredentialAndCompletesSyntheticProbe()
    {
        var ring = Path.Combine(folder, "synthetic-ring.json");
        File.WriteAllText(ring, JsonSerializer.Serialize(new {
            active = "k1", keys = new Dictionary<string, string> { ["k1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        var endpoint = new SkillAiEndpoint("openai", "openai", "https://api.openai.com/v1");
        var openAiDeployment = new SkillAiDeployment { Endpoints = [endpoint], KeyRingFile = ring };
        var secrets = new SkillAiSecrets(openAiDeployment);
        var openAiStore = new SkillAiStore(new Settings { DataDirectory = folder, MetadataProvider = "sqlite" }, openAiDeployment, secrets);
        openAiStore.Initialize();
        var apiKey = "synthetic-test-key-never-real";
        var cfg = openAiStore.Configuration().Configuration with {
            Enabled = true, EndpointId = endpoint.Id, Model = "synthetic-model",
            ExternalTransmissionApproved = true, InputUsdPerMillionTokens = 1m, OutputUsdPerMillionTokens = 1m
        };

        openAiStore.Save(new(cfg, apiKey, false, "Synthetic integration test"), "synthetic-operator");

        var reloaded = openAiStore.Configuration();
        Assert.True(reloaded.Configuration.Enabled);
        Assert.NotNull(reloaded.Ciphertext);
        Assert.DoesNotContain(apiKey, reloaded.Ciphertext);
        Assert.Equal(apiKey, secrets.Unprotect(reloaded.Ciphertext!, endpoint.Id));

        var job = openAiStore.Queue(null, Guid.NewGuid().ToString("N"), "synthetic-operator", "Synthetic provider probe");
        Assert.True(openAiStore.Start(job.Id));
        const string response = "{\"choices\":[{\"message\":{\"content\":\"OK\"}}],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":1}}";
        var transport = new SyntheticTransport(response);
        var lease = new PostgresSingleWriterLease(new Settings { DataDirectory = folder, MetadataProvider = "sqlite" });
        var gateway = new SkillAiGateway(openAiDeployment, secrets, openAiStore, transport, lease);
        var providerResponse = await gateway.CompleteAsync(job, Guid.NewGuid().ToString("N"),
            "{\"messages\":[{\"role\":\"user\",\"content\":\"Reply with OK.\"}]}", CancellationToken.None);

        Assert.Equal(response, providerResponse);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(apiKey, transport.Credential);
        Assert.DoesNotContain(apiKey, transport.Body);
        Assert.Equal("synthetic-model", JsonNode.Parse(transport.Body!)!["model"]!.GetValue<string>());
        Assert.True(openAiStore.HasCompletedInference(job.Id));
        Assert.Equal(1, openAiStore.Budget().Requests);
    }

    [Fact]
    public void MissingKeyringHasAStableSafeErrorCode()
    {
        var exception = Assert.Throws<SkillAiKeyringException>(() =>
            new SkillAiSecrets(new SkillAiDeployment()).Protect("synthetic-key", "openai"));
        Assert.Equal("Operator-managed AI keyring is not configured.", exception.Message);

        var invalidRing = Path.Combine(folder, "invalid-ring.json");
        File.WriteAllText(invalidRing, "{\"active\":\"k1\",\"keys\":{\"k1\":null}}");
        var invalid = Assert.Throws<SkillAiKeyringException>(() =>
            new SkillAiSecrets(new SkillAiDeployment { KeyRingFile = invalidRing }).Protect("synthetic-key", "openai"));
        Assert.Equal("Operator-managed AI keyring is unavailable or invalid.", invalid.Message);
    }

    [Fact]
    public void ProviderProbeErrorsAreClassifiedWithoutProviderResponseText()
    {
        Assert.Equal("provider_authentication_failed", SkillAiCoordinator.ProbeErrorCode(new HttpRequestException("secret body", null, HttpStatusCode.Unauthorized)));
        Assert.Equal("provider_model_or_endpoint_not_found", SkillAiCoordinator.ProbeErrorCode(new HttpRequestException("secret body", null, HttpStatusCode.NotFound)));
        Assert.Equal("provider_rate_limited", SkillAiCoordinator.ProbeErrorCode(new HttpRequestException("secret body", null, HttpStatusCode.TooManyRequests)));
        Assert.Equal("provider_unavailable", SkillAiCoordinator.ProbeErrorCode(new HttpRequestException("secret body", null, HttpStatusCode.BadGateway)));
        Assert.Equal("budget_exceeded", SkillAiCoordinator.ProbeErrorCode(new InvalidOperationException("budget_exceeded")));
    }

    [Fact]
    public void LlmReportRequiresCompletedInferenceMetadataAndCanBlockWithoutAutoApproval()
    {
        const string digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var report = JsonSerializer.SerializeToNode(new {
            sha256 = digest, exit_code = 0, report = new {
                execution_successful = true,
                analysis_completeness = new { is_complete = true, status = "complete", coverage_percent = 100 },
                metadata = new { llm_requested = true, llm_available = true, llm_used = true },
                risk_assessment = new { score = 92, severity = "HIGH", recommendation = "DO_NOT_INSTALL" },
                issues = new[] { new { severity = "HIGH" } }
            }
        })!;
        Assert.Equal("QUARANTINED", SkillScanResult.Parse(report.ToJsonString(), digest, expectLlm: true).State);
        report["report"]!["metadata"]!["llm_used"] = false;
        Assert.Equal("SCAN_FAILED", SkillScanResult.Parse(report.ToJsonString(), digest, expectLlm: true).State);
        report["report"]!["metadata"]!["llm_used"] = true;
        Assert.Equal("SCAN_FAILED", SkillScanResult.Parse(report.ToJsonString(), digest).State);
    }

    [Fact]
    public void UpgradeOfPopulatedSkillMetadataLeavesPriorSubmissionsIneligible()
    {
        var settings = new Settings { DataDirectory = folder, MetadataProvider = "sqlite" };
        var security = new SkillSecurityStore(settings);
        security.Initialize();
        var hash = new string('a', 64);
        Assert.True(security.TryStage("before", "1", "Synthetic", hash, $"skill-staging/{hash}.zip"));
        Assert.True(security.SaveResult("before", "1", hash, "NEEDS_REVIEW", 1, null, null));
        using (var db = new Database(settings).Open())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "ALTER TABLE skill_security_revisions DROP COLUMN ai_intake_revision";
            cmd.ExecuteNonQuery();
        }
        security.Initialize();
        security.Initialize();
        store.Save(new(store.Configuration().Configuration with {
            Enabled = true, Trigger = "new-only", EndpointId = Local.Id, Model = "synthetic"
        }, null, false, "Enable after upgrade"), "operator");
        Assert.Equal("NEEDS_REVIEW", security.Get("before", "1")!.State);
        Assert.Empty(store.AutomaticCandidates());
    }

    [Fact]
    public void NewOnlyIntakeExcludesHistoryBackfillsAndNewVersionsAcrossRestarts()
    {
        var settings = new Settings { DataDirectory = folder, MetadataProvider = "sqlite" };
        new Database(settings).Initialize();
        var security = new SkillSecurityStore(settings);
        security.Initialize();
        SkillSecurityStore.Revision Stage(string name, string version, char label, string state, bool receipt = true)
        {
            var hash = new string(label, 64);
            Assert.True(security.TryStage(name, version, "Synthetic", hash, $"skill-staging/{hash}.zip",
                receipt ? hash : null, receipt ? DateTimeOffset.UtcNow.AddDays(1).ToString("O") : null,
                store.NewSkillIntakeRevision()));
            Assert.True(security.SaveResult(name, version, hash, state, 0, null, null));
            return security.Get(name, version)!;
        }
        var pending = Stage("existing", "1", 'a', "NEEDS_REVIEW");
        var quarantined = Stage("held", "1", 'b', "QUARANTINED");
        var cfg = store.Configuration().Configuration with {
            Enabled = true, Trigger = "new-only", EndpointId = Local.Id, Model = "synthetic" };
        Assert.Throws<InvalidDataException>(() => (cfg with { RequireForApproval = true }).Validate(deployment, false));
        var active = store.Save(new(cfg, null, false, "New uploads only"), "operator").Configuration;
        Assert.Empty(store.AutomaticCandidates());
        var next = Stage("existing", "2", 'c', "NEEDS_REVIEW");
        var backfill = Stage("backfill", "1", 'd', "NEEDS_REVIEW", receipt: false);
        var fresh = Stage("fresh", "1", 'e', "NEEDS_REVIEW");
        Assert.True(security.TryTransition("held", "1", quarantined.Sha256, "QUARANTINED",
            "QUEUED", "operator", "Synthetic rescan"));
        Assert.True(security.SaveResult("held", "1", quarantined.Sha256, "NEEDS_REVIEW", 1, null, null));
        security.Initialize();
        var reopened = new SkillAiStore(settings, deployment, new SkillAiSecrets(deployment));
        reopened.Initialize();
        Assert.Equal("fresh", Assert.Single(reopened.AutomaticCandidates()).Name);
        foreach (var old in new[] { pending, quarantined, next, backfill })
            Assert.Throws<InvalidOperationException>(() => reopened.Queue(old, Guid.NewGuid().ToString("N"),
                "operator", "Historical job"));
        Assert.Equal("QUEUED", reopened.Queue(fresh, "", "system", "Eligible upload", automatic: true).State);
        Assert.Empty(store.AutomaticCandidates());
        reopened.Save(new(active, null, false, "Policy revision changed"), "operator");
        Assert.Empty(reopened.AutomaticCandidates());
        Assert.Throws<InvalidOperationException>(() =>
            reopened.Queue(fresh, "", "system", "Stale submission", automatic: true));
    }

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
