# Multiplayer resync for mod authors

Use [MultiplayerResync](../src/Multiplayer/MultiplayerResync.cs) from APIShared
0.89.0 for gameplay state that can change the next simulation decision.
APIShared coordinates comparison, the Vanilla repair, transfer and publication.
Your mod owns the meaning of its data, its lifetime and its validation.

## Choose a registration

| What must survive repair? | Registration | Automatic drift detection |
|---|---|---|
| A tick deadline, ordered sequence or identity table | [Typed state quick start](THIRD_PARTY_GUIDE.md#registering-a-complete-repair-participant) with `ResyncState.Counter`, `List` or `Map` | Built in |
| A detached immutable value with a custom encoding | [ResyncState<T>](../src/Multiplayer/ResyncState.cs) with an encoder and decoder | Built in |
| Existing state owned by your service | `TryRegister<T>` with capture, prepare and commit | Supply both `checkpoint` and `automatic: true` to request repair |
| A cache derived entirely from the repaired world | `TryRegisterRebuild` with start and completion callbacks | No record or comparison |

A record without automatic detection still participates when a repair runs.
A registration with automatic checkpoints can use `TryAssociateSaveRecord` for a same-owner
save record whose loaded simulation state it compares and restores. Save preparation can then
explain that repair is expected when the peers agreed on an intact automatic repair service.
A checkpoint alone provides diagnostics. Rebuild callbacks alone cannot
transfer private history. Keep local UI preferences out of simulation records.
For a pending UI action, remember `MultiplayerResync.Revision` when opening the
prompt and discard stale actions if it changes. This token is local to the process.

## Register existing state

The following example stores a gameplay flag whose valid values are zero
and one. The service instance must stay alive for the process. Call
`Register` once on Unity after native initialization and before the first
world or resolved lobby. Use the same registration on every peer.

```csharp
using System;
using System.IO;
using APIShared.Multiplayer;

sealed class GateState
{
    private bool open;
    private ResyncRegistration registration;

    public void Register(string ownerGuid)
    {
        if (!MultiplayerResync.TryRegister<bool>(
            ownerGuid, "gate-open", 1, 1, Capture, Prepare, value => open = value,
            out registration, out var reason, checkpoint: Capture, automatic: true))
            throw new InvalidOperationException(reason);
    }

    private byte[] Capture() => new byte[] { open ? (byte)1 : (byte)0 };

    private static bool Prepare(ReadOnlyMemory<byte> data)
    {
        if (data.Length != 1 || data.Span[0] > 1)
            throw new InvalidDataException("Invalid gate state");
        return data.Span[0] == 1;
    }

    // Called on the engine thread for an already synchronized MP decision.
    public void ApplyDecision(bool value)
    {
        if (registration != null && registration.CanSimulate) open = value;
    }

    public void ResetForNewWorld() => open = false;
}
```

Wire the reset into your [mission lifecycle](MISSION_LIFECYCLE.md) and restore
saved state separately when loading. Use `CanSimulate` for external real MP
hooks. Applying that check inside commit would discard the replacement during
repair. Continue using synchronized gameplay commands for ordinary player
input. A checkpoint cannot establish which player was allowed to issue a command.

## Migrate a consumer

1. Inventory the private data read by the next simulation tick. Include pending
   work, sequence numbers and random state if they affect the outcome.
   Prefer a shared service's existing record when it already owns the data.
2. Replace separate data and lifecycle registrations for the same record with
   one call. Pass existing suspension and reactivation logic as `started` and
   `completed`. Use the [early capture contract](THIRD_PARTY_GUIDE.md#early-capture-for-frozen-records)
   only when the bytes remain valid throughout repair. An optional `freeze`
   callback requires `captureAtStart: true` and a positive `order`.
3. Encode in stable order using shared identities and simulation ticks. Replace
   typed collection values on mutation. The encoder caches bytes until the
   next assignment. Validate lengths, ranges, identities and duplicates in
   prepare. Publish the detached result in a short, allocation-free commit
   that cannot throw. A failure during publication is terminal. APIShared
   cannot roll back arbitrary consumer writes.
4. Match the [record contract](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair)
   on all peers. Use a positive schema version and change it when the byte
   interpretation changes. The manifest also covers the maximum size,
   capture timing, checkpoint presence, automatic flag, reset policy,
   lifecycle order and callback flags. Check registration failures before
   enabling gameplay. Keep disabled records registered consistently.
5. For [deterministic reset](THIRD_PARTY_GUIDE.md#checkpoints-and-deterministic-reset)
   use the overload returning a registration and supply `prepareReset`. Only
   this policy treats a null capture as a reset request. Checkpoints always
   require bytes. A local abort never calls successful completion.

## Read the logs

| Observation | What to check |
|---|---|
| `RESYNC_MANIFEST` | Compare the declared capacity and record count. Declared bytes describe upper bounds. |
| `RESYNC_CHECKPOINT_CAPTURE_FAILED`, `RESYNC_CHECKPOINT_SEND_FAILED` or `RESYNC_CHECKPOINT_INCOMPLETE` | Fix the failing capture or missing report. A partial set cannot confirm drift. |
| `RESYNC_CHECKPOINT_MISMATCH` | Compare the named peer and record at the same tick. One sample is insufficient. |
| `RESYNC_DRIFT_CONFIRMED` | The same automatic record differs on the same peer across two complete samples 200 simulation ticks apart. The host still needs a safe Vanilla decision point. |
| `RESYNC_DRIFT_PERSISTS` | Automatic retries are suspended. Inspect the first writer after commit and whether the checkpoint encodes stable data. |
| `RESYNC_DATA_COMPLETED` | Compare repair number, requested records and transferred bytes. Matching records can complete with zero payload. |
| `reasonCode=roster-changed` during transfer | Check for a quit, disconnect or kick. The participant change ends the repair and the affected world. |

## Verify on two peers

- Change only a client-side test record. Check that the first gameplay reader
  sees the host value after one repair. Allow several further checkpoint
  intervals and check for repeated requests. Test persistent divergence and
  subsequent convergence separately.
- With matching large records and one differing small record, check that only
  the small record is requested. Then change enough records to exceed the
  128 MiB cache. Expect a single repair. An individual record still has a
  16 MiB limit. Partition larger state into stable bounded records at
  registration time, within the shared 1,024-record limit.
- Test cancelling and confirming quit in separate runs. Use the ESC menu while
  payload is moving. Verify that cancelling permits completion and that a
  confirmed departure ends both missions without publishing the partial transfer.
  Protect existing autosaves before long tests.

## Transfer details

[Protocol 5](../src/Multiplayer/MultiplayerResyncDataPacket.cs) sends whole
changed records in windows of up to eight 8 KiB chunks. A one-byte difference
in a large record can require the entire record. The
[snapshot cache](../src/Multiplayer/ResyncSnapshot.cs) can spill to local
temporary storage. The [provider contract](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair)
describes memory overhead, disk space, the 90-second inactivity deadline and
the completion barrier. The client rounds the requested total up to whole MiB.
The host sums outgoing payload across clients, so the two displays can differ.
