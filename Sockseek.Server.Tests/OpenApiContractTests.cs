using System.Reflection;
using System.Text.Json;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sockseek.Core;
using Sockseek.Core.Settings;
using Sockseek.Api;
using Sockseek.Server;
using Sockseek.Server.Persistence;
using Sockseek.Persistence.Read;

namespace Tests.Server;

[TestClass]
public class OpenApiContractTests
{
    [TestMethod]
    public async Task SubmissionsReadSafeMetadataAndDeleteAcceptedWork()
    {
        string directory = Directory.CreateTempSubdirectory("sockseek-submission-api-").FullName;
        try
        {
            await using var app = global::Tests.TestServerHost.Build([], new ServerOptions
            {
                Engine = new EngineSettings { LogLevel = LogLevel.None },
                Persistence = new ServerPersistenceOptions
                {
                    Enabled = true,
                    DataDirectory = directory,
                    RetentionEnabled = false,
                },
            }, "http://127.0.0.1:0");
            await app.StartAsync();
            try
            {
                var store = app.Services.GetRequiredService<PersistenceCoordinator>().Submissions!;
                Guid[] ids = Enumerable.Range(1, 3)
                    .Select(value => Guid.Parse($"40000000-0000-0000-0000-{value:x12}")).ToArray();
                foreach (Guid id in ids)
                    await store.CreateAsync(new SubmissionRegistration(
                        id, DateTimeOffset.FromUnixTimeMilliseconds(1000), 99,
                        "{\"retained\":\"not-public\"}", null, null, "artifact"));
                using var http = await global::Tests.TestServerHost.CreateHttpClientAsync(app);
                var client = new SockseekApiClient(http);
                SubmissionDetailDto retained = (await client.GetSubmissionAsync(ids[2]))!;
                Assert.AreEqual(0, retained.Summary.TotalJobCount);
                Assert.AreEqual(1, retained.Summary.Revision);
                var deleted = await client.DeleteSubmissionAsync(ids[1]);
                Assert.AreEqual(0, deleted.RejectedSubmissionCount);
                Assert.IsNull(await client.GetSubmissionAsync(ids[1]));
                using var response = await http.GetAsync($"/api/submissions/{ids[0]}");
                response.EnsureSuccessStatusCode();
                StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(),
                    new System.Text.RegularExpressions.Regex("specificationJson|not-public"));
                foreach (string path in new[] { "/api/jobs", "/api/jobs?includeAll=true" })
                {
                    using var jobsResponse = await http.GetAsync(path);
                    jobsResponse.EnsureSuccessStatusCode();
                    using var jobs = JsonDocument.Parse(await jobsResponse.Content.ReadAsStringAsync());
                    Assert.AreEqual(0, jobs.RootElement.GetProperty("items").GetArrayLength(),
                        "Optional job flags must default without making an unfiltered request invalid.");
                }
                Assert.AreEqual("{\"retained\":\"not-public\"}",
                    (await store.GetSubmissionAsync(ids[0]))!.SpecificationJson);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(nameof(UserBrowseDto))]
    [DataRow(nameof(UserProfileDto))]
    [DataRow(nameof(UserProfileSectionDto))]
    public void WireSchema_AcceptsResourcesWithOmittedUnknownFields(string resourceType)
    {
        string path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "docs", "openapi.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        JsonElement schema = resourceType == nameof(UserBrowseDto)
            ? schemas.GetProperty(nameof(StateDeltaDto)).GetProperty("properties").GetProperty("userBrowse")
            : schemas.GetProperty(resourceType);
        while (true)
        {
            if (schema.TryGetProperty("$ref", out var reference))
                schema = schemas.GetProperty(reference.GetString()!.Split('/')[^1]);
            else if (schema.TryGetProperty("anyOf", out var choices))
                schema = choices.EnumerateArray().Single(choice =>
                    !choice.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "null");
            else break;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        object resource;
        string[] unknownFields;
        string[] requiredFields;
        if (resourceType == nameof(UserBrowseDto))
        {
            resource = new UserBrowseDto(Guid.NewGuid(), "ExactPeer", UserBrowseState.Running,
                UserBrowsePhase.Receiving, 0, null, 0, 0, 0, now, now, null, null, 1);
            unknownFields = ["compressedBytesExpected", "expiresAtUtc", "failure"];
            requiredFields = ["browseId", "username", "state", "revision"];
        }
        else if (resourceType == nameof(UserProfileDto))
        {
            var unavailable = new UserProfileSectionDto(ResourceSectionState.Unavailable, "offline");
            resource = new UserProfileDto("ExactPeer", false, false,
                unavailable, unavailable, unavailable,
                null, null, null, null, null, null, null, null, null, now);
            unknownFields = ["description", "sharedFileCount", "sharedDirectoryCount", "averageUploadSpeed",
                "uploadCount", "uploadSlots", "queueLength", "hasFreeUploadSlot", "picture"];
            requiredFields = ["username", "uploadAccessBlocked", "privateMessagesBlocked", "observedAtUtc"];
        }
        else
        {
            resource = new UserProfileSectionDto(ResourceSectionState.Available, null);
            unknownFields = ["reason"];
            requiredFields = ["state"];
        }
        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(resource, SockseekApiJson.CreateSerializerOptions()));
        foreach (string field in unknownFields)
        {
            Assert.IsFalse(wire.RootElement.TryGetProperty(field, out _),
                "The configured wire serializer omits unknown nullable fields.");
            Assert.IsFalse(schema.GetProperty("required").EnumerateArray().Any(value => value.GetString() == field),
                $"The {resourceType} schema requires {field}, but a valid resource omits it.");
        }
        foreach (string field in requiredFields)
            Assert.IsTrue(schema.GetProperty("required").EnumerateArray().Any(value => value.GetString() == field),
                $"The non-null {resourceType}.{field} contract must remain required.");
    }

    [TestMethod]
    public void OpenApiDocument_FollowsTheWireConventions()
    {
        string documentPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "docs", "openapi.json"));
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(documentPath));
        Assert.AreEqual(ExpectedOpenApiVersion(),
            document.RootElement.GetProperty("info").GetProperty("version").GetString());

        // Enum values and "kind" discriminators are PascalCase names; the print
        // flags are the one numeric set because they combine.
        var pascal = new System.Text.RegularExpressions.Regex("^[A-Z][A-Za-z0-9]*$");
        var offenders = new List<string>();
        foreach (JsonProperty schema in document.RootElement.GetProperty("components").GetProperty("schemas").EnumerateObject())
        {
            if (schema.Name is nameof(ServerPrintOption) or nameof(LiveProtocolContractVersion)
                or nameof(ChatLiveMessageTailSize) or nameof(LiveServerMessage))
                continue;
            if (schema.Value.TryGetProperty("enum", out JsonElement values))
                offenders.AddRange(values.EnumerateArray()
                    .Where(value => value.ValueKind != JsonValueKind.Null
                        && (value.ValueKind != JsonValueKind.String || !pascal.IsMatch(value.GetString()!)))
                    .Select(value => $"{schema.Name}: {value}"));
            if (schema.Value.TryGetProperty("discriminator", out JsonElement discriminator)
                && discriminator.TryGetProperty("mapping", out JsonElement mapping))
                offenders.AddRange(mapping.EnumerateObject()
                    .Where(kind => !pascal.IsMatch(kind.Name))
                    .Select(kind => $"{schema.Name} kind: {kind.Name}"));
        }
        Assert.AreEqual(0, offenders.Count, string.Join("\n", offenders));
    }

    private static string ExpectedOpenApiVersion()
    {
        var assemblyVersion = typeof(ServerHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(ServerHost).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        var metadataIndex = assemblyVersion.IndexOf('+', StringComparison.Ordinal);
        return metadataIndex >= 0 ? assemblyVersion[..metadataIndex] : assemblyVersion;
    }

    [TestMethod]
    public void ApiAssembly_DoesNotDependOnCore()
    {
        Assembly apiAssembly = typeof(SockseekApiClient).Assembly;
        string coreAssemblyName = typeof(DownloadSettings).Assembly.GetName().Name!;

        Assert.IsFalse(
            apiAssembly.GetReferencedAssemblies().Any(reference =>
                string.Equals(reference.Name, coreAssemblyName, StringComparison.Ordinal)),
            "The public API contracts and remote client must not reference Sockseek.Core.");
    }

    [TestMethod]
    public void SettingsEnumsAreNamesAndPrintFlagsCombineAsANumber()
    {
        ServerPrintOption combinedPrint = ServerPrintOption.Jobs | ServerPrintOption.Full;
        var settings = new DownloadSettingsPatchDto(
            Output: new OutputSettingsPatchDto(AlbumArtOption: AlbumArtOption.Largest),
            Skip: new SkipSettingsPatchDto(SkipCheck: SkipCheck.Preferred),
            Extraction: new ExtractionSettingsPatchDto(
                InputType: ServerInputType.SoulseekLink,
                RequestedMode: ExtractionMode.General),
            PrintOption: combinedPrint);
        var behavior = new DownloadBehaviorPolicyDto(Album: DownloadBehavior.Manual);
        using JsonDocument settingsJson = JsonDocument.Parse(JsonSerializer.Serialize(
            settings,
            SockseekApiJsonContext.Default.DownloadSettingsPatchDto));
        using JsonDocument behaviorJson = JsonDocument.Parse(JsonSerializer.Serialize(
            behavior,
            SockseekApiJsonContext.Default.DownloadBehaviorPolicyDto));

        Assert.AreEqual(JsonValueKind.Number, settingsJson.RootElement.GetProperty("printOption").ValueKind);
        Assert.AreEqual((int)combinedPrint, settingsJson.RootElement.GetProperty("printOption").GetInt32());
        Assert.AreEqual("Largest", settingsJson.RootElement.GetProperty("output").GetProperty("albumArtOption").GetString());
        Assert.AreEqual("Preferred", settingsJson.RootElement.GetProperty("skip").GetProperty("skipCheck").GetString());
        Assert.AreEqual("SoulseekLink", settingsJson.RootElement.GetProperty("extraction").GetProperty("inputType").GetString());
        Assert.AreEqual("General", settingsJson.RootElement.GetProperty("extraction").GetProperty("requestedMode").GetString());
        Assert.AreEqual("Manual", behaviorJson.RootElement.GetProperty("album").GetString());
        Assert.AreEqual(combinedPrint, (PrintOption.Jobs | PrintOption.Full).ToServer());
        Assert.AreEqual(PrintOption.Jobs | PrintOption.Full, combinedPrint.ToCore());
    }

    [TestMethod]
    public void SockseekApiJsonContext_CoversApiDtoContracts()
    {
        var dtoTypes = typeof(SockseekApiJsonContext).Assembly
            .GetTypes()
            .Where(type =>
                type.IsPublic
                && type.Namespace == typeof(SockseekApiJsonContext).Namespace
                && type.Name.EndsWith("Dto", StringComparison.Ordinal)
                && !type.ContainsGenericParameters)
            .OrderBy(type => type.FullName)
            .ToList();

        var closedGenericDtoTypes = new[]
        {
            typeof(CollectionPatchDto<string>),
            typeof(CollectionPatchDto<RegexRuleDto>),
        };

        var missing = dtoTypes
            .Concat(closedGenericDtoTypes)
            .Distinct()
            .Where(type => !HasApiJsonTypeInfo(type))
            .Select(type => type.FullName)
            .ToList();

        Assert.AreEqual(
            0,
            missing.Count,
            "Missing SockseekApiJsonContext metadata for:" + "\n" + string.Join("\n", missing));
    }

    [TestMethod]
    public void LiveBatch_JsonRoundTrip_PreservesTypedDeltaAndPolymorphicActivity()
    {
        var workflowId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var summary = TestJobSummary.Create(ServerJobKind.Search, jobId, workflowId, displayId: 4,
            state: JobLifecycleState.Running, phase: JobActivityPhase.Searching, name: "item", query: "query");
        var batch = new StateUpdateBatchDto(
            StateStreamScopeDto.Workflow(workflowId),
            epoch,
            7,
            8,
            DateTimeOffset.UtcNow,
            StateDeltaDto.Empty with
            {
                Jobs =
                [
                    new JobDeltaDto(
                        jobId,
                        1,
                        Added: summary with { Revision = 1 }),
                ],
            },
            [
                new ActivityEventDto(
                    8,
                    DateTimeOffset.UtcNow,
                    "job.message",
                    workflowId,
                    jobId,
                    null,
                    new JobMessageActivityDto(4, "Information", "test", "hello")),
                new ActivityEventDto(
                    9,
                    DateTimeOffset.UtcNow,
                    "workflow.message",
                    workflowId,
                    null,
                    null,
                    new WorkflowMessageActivityDto("Information", "test", "monitor attached")),
            ]);
        ActivityPayloadDto[] otherActivities =
        [
            new JobStatusActivityDto(4, "Running"),
            new DiagnosticActivityDto(4, "job", "failed", "IOException", "test detail", null),
            new ExtractionStartedActivityDto(4, "input", null, "extractor"),
            new DownloadAttemptFailedActivityDto(4, "Peer", @"Root\File.flac", "/output/file.flac",
                1, 3, "IOException", "retry"),
            new TrackBatchResolvedActivityDto(4, true, ServerPrintOption.Full, 1, 2, 3),
        ];
        batch = batch with { Activity = [.. batch.Activity, .. otherActivities.Select((payload, index) =>
            new ActivityEventDto(10 + index, DateTimeOffset.UtcNow, "test", workflowId, jobId, null, payload))] };
        var options = SockseekApiJson.CreateSerializerOptions();

        string json = JsonSerializer.Serialize(batch, options);
        var roundTripped = JsonSerializer.Deserialize<StateUpdateBatchDto>(json, options);

        Assert.IsNotNull(roundTripped);
        Assert.AreEqual(batch.Scope, roundTripped.Scope);
        Assert.AreEqual(epoch, roundTripped.Epoch);
        Assert.AreEqual(jobId, roundTripped.State.Jobs.Single().Added?.JobId);
        Assert.IsInstanceOfType<JobMessageActivityDto>(roundTripped.Activity[0].Payload);
        var jobMessage = (JobMessageActivityDto)roundTripped.Activity[0].Payload;
        Assert.AreEqual("hello", jobMessage.Message);
        Assert.IsInstanceOfType<WorkflowMessageActivityDto>(
            roundTripped.Activity[1].Payload);
        var workflowMessage = (WorkflowMessageActivityDto)roundTripped.Activity[1].Payload;
        Assert.AreEqual("monitor attached", workflowMessage.Message);
        StringAssert.Contains(json, "\"kind\":\"JobMessage\"");
        StringAssert.Contains(json, "\"kind\":\"WorkflowMessage\"");

        CollectionAssert.AreEqual(batch.Activity.Select(item => item.Payload.GetType()).ToArray(),
            roundTripped.Activity.Select(item => item.Payload.GetType()).ToArray());
    }

    [TestMethod]
    public async Task ServerInfo_AdvertisesProductAndLiveProtocolVersions()
    {
        string url = "http://127.0.0.1:0";
        await using var app = TestServerHost.Build([], new ServerOptions
        {
            Engine = new EngineSettings(),
            DefaultDownload = new DownloadSettings(),
            Profiles = ProfileCatalog.Empty,
        }, url);

        await app.StartAsync();
        url = app.Urls.Single();
        try
        {
            using var http = await global::Tests.TestServerHost.CreateHttpClientAsync(app);
            var info = await new SockseekApiClient(http).GetServerInfoAsync();

            Assert.AreEqual(LiveProtocol.Version, info.LiveProtocolVersion);
            Assert.AreEqual(ProductVersion.Display, info.Version);
            using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(url),
            };
            using var root = await noRedirect.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.Redirect, root.StatusCode);
            Assert.IsNotNull(root.Headers.Location);
            Assert.AreEqual(new Uri(noRedirect.BaseAddress, "/api/server/info"),
                new Uri(noRedirect.BaseAddress, root.Headers.Location));
            // A proxy can strip the public prefix before forwarding this same request.
            var publicRoot = new Uri(noRedirect.BaseAddress, "/music/");
            Assert.AreEqual("/music/api/server/info", new Uri(publicRoot, root.Headers.Location).AbsolutePath);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static bool HasApiJsonTypeInfo(Type type)
    {
        try
        {
            return SockseekApiJsonContext.Default.GetTypeInfo(type) != null;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }


}
