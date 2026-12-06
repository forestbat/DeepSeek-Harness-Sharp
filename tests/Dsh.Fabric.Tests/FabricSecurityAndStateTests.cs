using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime;
using Dsh.Fabric.Runtime.Services;
using Dsh.Fabric.Services;
using Dsh.Runtime;

namespace Dsh.Fabric.Tests;

public sealed class FabricSecurityAndStateTests
{
    [Fact]
    public async Task SpaceState_RejectsForgedSignatures_OwnerChanges_Downgrades_ChainForks_AndUnauthorizedSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var ownerId = FabricIdentity.LoadOrCreate(Path.Combine(root, "o"));
            var memberId = FabricIdentity.LoadOrCreate(Path.Combine(root, "m"));
            var strangerId = FabricIdentity.LoadOrCreate(Path.Combine(root, "x"));

            var ownerStore = FabricStateStore.Load(Path.Combine(root, "o"), ownerId);
            var memberStore = FabricStateStore.Load(Path.Combine(root, "m"), memberId);

            var (_, _, createdObj) = await ownerStore.ExecuteMutationAsync("space_create", NewRequestId(), new JsonObject { ["name"] = "mesh" }, () =>
                ("space_created", ownerStore.SpaceCreateLocked("mesh"), false), ct);
            var spaceId = createdObj!["space_id"]!.GetValue<string>();

            var token = (await ownerStore.ReadAsync(() => ownerStore.CreateInvitationTokenLocked(spaceId, 60_000, ownerId.EndpointId), ct)).Value;
            var enrolled = await ownerStore.RedeemInvitationOnIssuerAsync(memberId.EndpointId, string.Empty, token, ct);
            await memberStore.ApplySpaceFromPeerAsync(ownerId.EndpointId, null, enrolled, ct, spaceId);

            // Grant capability -> generation 3.
            var granted = await ownerStore.ExecuteMutationAsync("space_grant", NewRequestId(), new JsonObject { ["space_id"] = spaceId }, () =>
                ("space_granted", ownerStore.GrantLocked(spaceId, memberId.EndpointId, filesRead: true, filesWrite: false, exec: false, shell: false, proxy: false, process: false, agent: false, service: false), true), ct);
            Assert.NotNull(granted.Payload);

            var gen3Payload = (await ownerStore.GetSyncPayloadForPeerAsync(memberId.EndpointId, ct)).Single();

            // 1) Forged signature on tampered Space fails.
            var forged = (JsonObject)gen3Payload.DeepClone();
            forged["name"] = "tampered";
            await Assert.ThrowsAsync<FabricApiException>(() => memberStore.ApplySpaceFromPeerAsync(ownerId.EndpointId, null, forged, ct));

            // 2) Generation downgrade (gen 2 after valid gen 3) is rejected.
            await memberStore.ApplySpaceFromPeerAsync(ownerId.EndpointId, null, gen3Payload, ct);
            await Assert.ThrowsAsync<FabricApiException>(() => memberStore.ApplySpaceFromPeerAsync(ownerId.EndpointId, null, enrolled, ct));

            // 3) Owner change is rejected.
            var ownerChanged = (JsonObject)gen3Payload.DeepClone();
            ownerChanged["owner_endpoint_id"] = strangerId.EndpointId;
            await Assert.ThrowsAsync<FabricApiException>(() => memberStore.ApplySpaceFromPeerAsync(strangerId.EndpointId, null, ownerChanged, ct));

            // 4) Broken +1 PrevChainHash fails even when re-signed by a peer key.
            var badChain = FabricSpaceRecord.FromJson(gen3Payload);
            badChain.Generation++;
            badChain.PrevChainHash = new string('0', 64);
            badChain.ChainHash = new string('f', 64);
            badChain.OwnerSignature = FabricStateStore.Base64UrlEncode(ownerId.Sign(badChain.CanonicalSigningBytes()));
            await Assert.ThrowsAsync<FabricApiException>(() => memberStore.ApplySpaceFromPeerAsync(ownerId.EndpointId, null, badChain.ToPersistedJson(), ct));

            // 5) Unauthorized stranger sync call fails cleanly without polluting known_peers.
            await Assert.ThrowsAsync<FabricApiException>(() => ownerStore.SyncSpacesFromPeerAsync(strangerId.EndpointId, "127.0.0.1:9", new JsonArray(), ct));
            Assert.Null(await ownerStore.ResolvePeerAddressAsync(strangerId.EndpointId, ct));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task StateStore_BoundsInvitationsAndKnownPeers()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var ownerId = FabricIdentity.LoadOrCreate(Path.Combine(root, "o"));
            var store = FabricStateStore.Load(Path.Combine(root, "o"), ownerId);
            var (_, _, spaceSummary) = await store.ExecuteMutationAsync("space_create", NewRequestId(), new JsonObject { ["name"] = "bounded" }, () =>
                ("space_created", store.SpaceCreateLocked("bounded"), false), ct);
            var spaceId = spaceSummary!["space_id"]!.GetValue<string>();

            await store.MutateWithoutBumpAsync(() =>
            {
                for (var i = 0; i < 270; i++)
                    _ = store.CreateInvitationTokenLocked(spaceId, 60_000, ownerId.EndpointId);
            }, ct);

            for (var i = 0; i < 530; i++)
            {
                var fakePeerId = Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(i)));
                await store.RememberPeerAsync(fakePeerId, $"127.0.0.1:{10_000 + i}", "peer", ct);
            }

            await store.ExecuteMutationAsync("public_relay_disable", NewRequestId(), new JsonObject(), () =>
            {
                store.ConfigurePublicRelayLocked(null);
                return ("public_relay_status", store.PublicRelayStatusLocked(), false);
            }, ct);

            var persisted = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "o", "state.json"), ct))!.AsObject();
            Assert.True(persisted["invitations"]!.AsArray().Count <= 256);
            Assert.True(persisted["known_peers"]!.AsObject().Count <= 512);
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task DirectTcp_ServicesEnforceSafetyBlacklist_AndScrubSensitiveEnvironment()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var exposedDir = Path.Combine(root, "work");
            var blockedDir = Path.Combine(exposedDir, ".secret");
            Directory.CreateDirectory(blockedDir);
            var allowedFile = Path.Combine(exposedDir, "ok.txt");
            var blockedFile = Path.Combine(blockedDir, "cred.txt");
            await File.WriteAllTextAsync(allowedFile, "hello", ct);
            await File.WriteAllTextAsync(blockedFile, "secret", ct);

            var policy = new PermissionRules
            {
                Blacklist = new Dictionary<string, PermissionMatcher>
                {
                    ["deny-secret-files"] = new()
                    {
                        Tool = ["fabric_files", "fabric_transfer"],
                        Path = Path.Combine(blockedDir, "**"),
                    },
                    ["deny-bad-exec"] = new()
                    {
                        Tool = ["fabric_exec", "fabric_process"],
                        Args = new Dictionary<string, string> { ["command"] = "*forbidden-arg*" },
                    },
                },
            };

            await using var server = await FabricRuntimeHost.StartAsync(Path.Combine(root, "s"), policy, ct);
            await using var client = await FabricRuntimeHost.StartAsync(Path.Combine(root, "c"), ct);

            var serverClient = new FabricClient(Path.Combine(root, "s"));
            var memberClient = new FabricClient(Path.Combine(root, "c"));

            var spaceResp = await serverClient.CallAsync(new JsonObject
            {
                ["operation"] = "space_create",
                ["request_id"] = NewRequestId(),
                ["name"] = "secure-space",
            }, ct);
            var spaceId = spaceResp.GetProperty("result").GetProperty("payload").GetProperty("space_id").GetString()!;

            var invitePath = Path.Combine(root, "invite.txt");
            await serverClient.CallAsync(new JsonObject
            {
                ["operation"] = "space_invite",
                ["request_id"] = NewRequestId(),
                ["space_id"] = spaceId,
                ["ttl_ms"] = 60_000,
                ["output_path"] = invitePath,
            }, ct);

            await memberClient.CallAsync(new JsonObject
            {
                ["operation"] = "space_redeem",
                ["request_id"] = NewRequestId(),
                ["invitation"] = await File.ReadAllTextAsync(invitePath, ct),
            }, ct);

            await serverClient.CallAsync(new JsonObject
            {
                ["operation"] = "space_grant",
                ["request_id"] = NewRequestId(),
                ["space_id"] = spaceId,
                ["peer_endpoint_id"] = client.EndpointId,
                ["files_read"] = true,
                ["files_write"] = false,
                ["exec"] = true,
                ["shell"] = false,
                ["proxy"] = false,
                ["process"] = true,
                ["agent"] = false,
                ["service"] = false,
            }, ct);

            await serverClient.CallAsync(new JsonObject
            {
                ["operation"] = "service_expose",
                ["request_id"] = NewRequestId(),
                ["space_id"] = spaceId,
                ["kind"] = "files_root",
                ["root"] = "work",
                ["path"] = exposedDir,
                ["access"] = "read_only",
                ["host"] = null,
                ["port_start"] = null,
                ["port_end"] = null,
                ["agent"] = null,
                ["service"] = null,
            }, ct);

            await serverClient.CallAsync(new JsonObject
            {
                ["operation"] = "service_expose",
                ["request_id"] = NewRequestId(),
                ["space_id"] = spaceId,
                ["kind"] = "exec",
                ["root"] = null,
                ["path"] = null,
                ["access"] = null,
                ["host"] = null,
                ["port_start"] = null,
                ["port_end"] = null,
                ["agent"] = null,
                ["service"] = null,
            }, ct);

            // Allowed file read works over DirectTcp.
            var okBody = FabricServiceRequests.Read("work:/ok.txt", 0, 64);
            await using (var okSession = await FabricServiceSession.OpenAsync(memberClient, server.EndpointId, "files", NewRequestId(), okBody, ct))
            {
                var accept = await okSession.ReadAsync(ct);
                Assert.Equal(FabricFrameKind.Accept, accept.Kind);
                var data = await okSession.ReadAsync(ct);
                Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(data.Data.Span));
                var outcome = await okSession.ReadAsync(ct);
                Assert.Equal(FabricFrameKind.Outcome, outcome.Kind);
            }

            // Blacklisted file path is denied with UnauthorizedStatus on both files & transfer.
            var blockedBody = FabricServiceRequests.Read("work:/.secret/cred.txt", 0, 64);
            var fileErr = await Assert.ThrowsAsync<FabricServiceException>(async () =>
            {
                await using var blockedSession = await FabricServiceSession.OpenAsync(memberClient, server.EndpointId, "files", NewRequestId(), blockedBody, ct);
                _ = await blockedSession.ReadAsync(ct);
            });
            Assert.Equal(FabricProtocolConstants.UnauthorizedStatus, fileErr.Status);

            var transferErr = await Assert.ThrowsAsync<FabricServiceException>(() =>
                FabricFileTransfer.DownloadAsync(memberClient, server.EndpointId, "work:/.secret/cred.txt", Path.Combine(root, "dl.txt"), NewRequestId(), replace: true, resume: false, cancellationToken: ct));
            Assert.Equal(FabricProtocolConstants.UnauthorizedStatus, transferErr.Status);

            // Blacklisted command arg in exec is denied.
            var blockedExec = FabricServiceRequests.Exec("dotnet", ["forbidden-arg"], exposedDir, stdin: false, 5_000UL);
            var execErr = await Assert.ThrowsAsync<FabricServiceException>(async () =>
            {
                await using var execSession = await FabricServiceSession.OpenAsync(memberClient, server.EndpointId, "exec", NewRequestId(), blockedExec, ct);
                _ = await execSession.ReadAsync(ct);
            });
            Assert.Equal(FabricProtocolConstants.UnauthorizedStatus, execErr.Status);

            // Verify FabricProcessEnvironment strips credentials, DSH_*, and hosted MSBuild vars while retaining safe keys.
            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = "/usr/bin",
                ["DSH_INTERNAL_FLAG"] = "1",
                ["DEEPSEEK_API_KEY"] = "sk-test",
                ["DB_PASSWORD"] = "pw",
                ["CLIENT_SECRET"] = "sec",
                ["AUTH_TOKEN"] = "tok",
                ["MSBUILD_EXE_PATH"] = "/tmp/msbuild",
            };
            FabricProcessEnvironment.Scrub(env);
            Assert.Equal(["PATH"], env.Keys.ToArray());
        }
        finally { DeleteTempDirectory(root); }
    }

    private static string NewRequestId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static string CreateCompactTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fs-{Guid.NewGuid():N}"[..11]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
