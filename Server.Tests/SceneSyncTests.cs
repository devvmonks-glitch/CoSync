using CoSync.Protocol;

namespace CoSync.Server.Tests;

public sealed class SceneSyncTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    static string NewId() => Guid.NewGuid().ToString("N");

    static SceneOps Move(string scene, string objectGuid, float x) => new()
    {
        SceneGuid = scene,
        Ops =
        {
            new SceneOp
            {
                Kind = OpKind.SetProperties,
                ObjectGuid = objectGuid,
                ComponentKey = "UnityEngine.Transform#0",
                Props = { new PropEntry { Path = "m_LocalPosition", Kind = PropKind.Floats, Floats = new[] { x, 0f, 0f } } },
            },
        },
    };

    async Task<(TestClient alice, int aliceId, TestClient bob, int bobId)> ConnectBothAsync()
    {
        var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        var aliceId = (await alice.ReceiveAsync<Welcome>()).YourUserId;
        var bob = await server.ConnectAsync(ServerFixture.BobToken);
        var bobId = (await bob.ReceiveAsync<Welcome>()).YourUserId;
        return (alice, aliceId, bob, bobId);
    }

    static async Task SubscribeAsync(TestClient client, string scene, long fromSeq = 0)
    {
        await client.SendAsync(new SceneSubscribe { Scenes = { new SceneCursor { SceneGuid = scene, FromSeq = fromSeq } } });
        await client.ReceiveUntilAsync<SceneSynced>(s => s.SceneGuid == scene);
    }

    [Fact]
    public async Task Ops_reach_only_subscribers_with_server_stamped_seq_and_sender()
    {
        var (alice, aliceId, bob, _) = await ConnectBothAsync();
        await using var _a = alice;
        await using var _b = bob;
        var scene = NewId();
        var otherScene = NewId();
        await SubscribeAsync(alice, scene);
        await SubscribeAsync(bob, scene);

        var op = Move(scene, NewId(), 3f);
        op.Seq = 999;
        op.UserId = 12345;
        await alice.SendAsync(op);

        var received = await bob.ReceiveUntilAsync<SceneOps>();
        Assert.Equal(aliceId, received.UserId);
        Assert.NotEqual(999, received.Seq);
        Assert.Equal(3f, received.Ops.Single().Props.Single().Floats[0]);

        // Bob isn't in otherScene, so the next op he sees must be a later one in his scene.
        await alice.SendAsync(Move(otherScene, NewId(), 1f));
        await alice.SendAsync(Move(scene, NewId(), 2f));
        var next = await bob.ReceiveUntilAsync<SceneOps>();
        Assert.Equal(scene, next.SceneGuid);
        Assert.Equal(2f, next.Ops.Single().Props.Single().Floats[0]);
        Assert.True(next.Seq > received.Seq);
    }

    [Fact]
    public async Task Late_subscriber_gets_the_backlog_after_its_cursor()
    {
        var scene = NewId();
        long firstSeq;
        await using (var alice = await server.ConnectAsync(ServerFixture.AliceToken))
        {
            await alice.ReceiveAsync<Welcome>();
            await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
            await bob.ReceiveAsync<Welcome>();
            await SubscribeAsync(bob, scene);

            await alice.SendAsync(Move(scene, NewId(), 1f));
            firstSeq = (await bob.ReceiveUntilAsync<SceneOps>()).Seq;
            await alice.SendAsync(Move(scene, NewId(), 2f));
            await bob.ReceiveUntilAsync<SceneOps>();
        }

        await using var late = await server.ConnectAsync(ServerFixture.BobToken);
        await late.ReceiveAsync<Welcome>();

        // Everything:
        await late.SendAsync(new SceneSubscribe { Scenes = { new SceneCursor { SceneGuid = scene } } });
        Assert.Equal(1f, (await late.ReceiveUntilAsync<SceneOps>()).Ops[0].Props[0].Floats[0]);
        Assert.Equal(2f, (await late.ReceiveUntilAsync<SceneOps>()).Ops[0].Props[0].Floats[0]);
        var synced = await late.ReceiveUntilAsync<SceneSynced>();
        Assert.True(synced.Seq > firstSeq);

        // Resubscribing from the first op's seq only replays what came after it.
        await late.SendAsync(new SceneSubscribe());
        await late.SendAsync(new SceneSubscribe { Scenes = { new SceneCursor { SceneGuid = scene, FromSeq = firstSeq } } });
        var replay = await late.ReceiveUntilAsync<SceneOps>();
        Assert.Equal(2f, replay.Ops[0].Props[0].Floats[0]);
        Assert.IsType<SceneSynced>(await late.ReceiveAsync());
    }

    [Fact]
    public async Task Locked_objects_reject_other_users_ops_until_released()
    {
        var (alice, aliceId, bob, bobId) = await ConnectBothAsync();
        await using var _b = bob;
        var scene = NewId();
        var cube = NewId();
        await SubscribeAsync(alice, scene);
        await SubscribeAsync(bob, scene);

        await alice.SendAsync(new LockRequest { ObjectGuids = { cube } });
        var granted = await bob.ReceiveUntilAsync<LocksChanged>(l => l.UserId == aliceId);
        Assert.Equal(new[] { cube }, granted.ObjectGuids);

        // Bob can't take the lock...
        await bob.SendAsync(new LockRequest { ObjectGuids = { cube } });
        var bobLocks = await bob.ReceiveUntilAsync<LocksChanged>(l => l.UserId == bobId);
        Assert.Empty(bobLocks.ObjectGuids);

        // ...or edit the object.
        await bob.SendAsync(Move(scene, cube, 5f));
        var rejected = await bob.ReceiveUntilAsync<OpRejected>();
        Assert.Equal(new[] { cube }, rejected.ObjectGuids);

        // Alice can.
        await alice.SendAsync(Move(scene, cube, 6f));
        Assert.Equal(6f, (await bob.ReceiveUntilAsync<SceneOps>()).Ops[0].Props[0].Floats[0]);

        // Disconnecting releases Alice's locks.
        await alice.DisposeAsync();
        var released = await bob.ReceiveUntilAsync<LocksChanged>(l => l.UserId == aliceId);
        Assert.Empty(released.ObjectGuids);
        await bob.SendAsync(new LockRequest { ObjectGuids = { cube } });
        Assert.Equal(new[] { cube }, (await bob.ReceiveUntilAsync<LocksChanged>(l => l.UserId == bobId)).ObjectGuids);
    }

    [Fact]
    public async Task New_user_learns_existing_locks_on_join()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        var aliceId = (await alice.ReceiveAsync<Welcome>()).YourUserId;
        var cube = NewId();
        await alice.SendAsync(new LockRequest { ObjectGuids = { cube } });
        await alice.ReceiveUntilAsync<LocksChanged>();

        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();
        var locks = await bob.ReceiveUntilAsync<LocksChanged>(l => l.UserId == aliceId);
        Assert.Contains(cube, locks.ObjectGuids);
    }
}

public sealed class SceneWireTests
{
    [Fact]
    public void Round_trips_every_op_and_property_kind()
    {
        var original = new SceneOps
        {
            Seq = 42,
            UserId = 3,
            SceneGuid = "scene",
            Ops =
            {
                new SceneOp
                {
                    Kind = OpKind.Upsert,
                    ObjectGuid = "obj",
                    State = new ObjectState
                    {
                        Guid = "obj",
                        ParentGuid = "parent",
                        SiblingIndex = 2,
                        PrefabAssetGuid = "prefab",
                        PrefabFileId = 1234567890123,
                        Components =
                        {
                            new ComponentState
                            {
                                Key = "GameObject",
                                Props =
                                {
                                    new PropEntry { Path = "m_Name", Kind = PropKind.String, Str = "Crate ✓" },
                                    new PropEntry { Path = "m_IsActive", Kind = PropKind.Int, Int = 1 },
                                },
                            },
                            new ComponentState
                            {
                                Key = "UnityEngine.Light#0",
                                TypeName = "UnityEngine.Light, UnityEngine.CoreModule",
                                Props =
                                {
                                    new PropEntry { Path = "m_Intensity", Kind = PropKind.Float, Float = 1.5 },
                                    new PropEntry { Path = "m_Color", Kind = PropKind.Floats, Floats = new[] { 1f, 0.5f, 0f, 1f } },
                                    new PropEntry { Path = "m_Area", Kind = PropKind.Ints, Ints = new[] { 1, 2 } },
                                    new PropEntry { Path = "m_Cookie", Kind = PropKind.ObjRef, RefKind = RefKind.Asset, RefGuid = "tex", RefFileId = 2800000 },
                                    new PropEntry { Path = "m_Target", Kind = PropKind.ObjRef, RefKind = RefKind.SceneObject, RefGuid = "other", RefComponent = "UnityEngine.Transform#0" },
                                },
                            },
                        },
                    },
                },
                new SceneOp { Kind = OpKind.Destroy, ObjectGuid = "gone" },
                new SceneOp { Kind = OpKind.SetParent, ObjectGuid = "child", ParentGuid = "", SiblingIndex = 7 },
                new SceneOp
                {
                    Kind = OpKind.SetComponents,
                    ObjectGuid = "obj",
                    ComponentKeys = { "UnityEngine.Transform#0", "UnityEngine.BoxCollider#0" },
                    TypeNames = { "UnityEngine.Transform, UnityEngine.CoreModule", "UnityEngine.BoxCollider, UnityEngine.PhysicsModule" },
                },
            },
        };

        var bytes = Wire.Encode(original);
        var decoded = Assert.IsType<SceneOps>(Wire.Decode(bytes, bytes.Length));

        Assert.Equal(42, decoded.Seq);
        Assert.Equal(4, decoded.Ops.Count);
        var state = decoded.Ops[0].State;
        Assert.Equal("parent", state.ParentGuid);
        Assert.Equal(1234567890123, state.PrefabFileId);
        Assert.Equal("Crate ✓", state.Components[0].Props[0].Str);
        var light = state.Components[1].Props;
        Assert.Equal(1.5, light[0].Float);
        Assert.Equal(0.5f, light[1].Floats[1]);
        Assert.Equal(2, light[2].Ints[1]);
        Assert.Equal(RefKind.Asset, light[3].RefKind);
        Assert.Equal(2800000, light[3].RefFileId);
        Assert.Equal("UnityEngine.Transform#0", light[4].RefComponent);
        Assert.Equal(OpKind.Destroy, decoded.Ops[1].Kind);
        Assert.Equal(7, decoded.Ops[2].SiblingIndex);
        Assert.Equal("UnityEngine.BoxCollider, UnityEngine.PhysicsModule", decoded.Ops[3].TypeNames[1]);
    }
}
