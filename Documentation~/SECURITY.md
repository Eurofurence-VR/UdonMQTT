# UdonMQTT security model

What the world trusts, what it does not, and why the package is built the way it is.
Written for the 2.2 security manager (2026-10-17). Sources are VRChat's creator
documentation and feedback board unless marked *community*.

## The two trust anchors

1. **`NetworkCalling.CallingPlayer`** is set by the VRChat servers for every network
   event with parameters. Staff: it is "guaranteed to be accurate, even if someone uses
   malicious means of generating events". Every receiver authorizes the calling player
   itself and never trusts a player id, name or role carried *inside* a payload.
   https://feedback.vrchat.com/udon/p/include-player-that-sent-the-custom-network-event
2. **`VRCPlayerApi.isInstanceOwner`** is true only for the creator of an Invite,
   Invite+, Friends or Friends+ instance. It is **false for everyone in Public and Group
   instances** and in Build & Test. VRChat's own advice: use it instead of `isMaster`.
   https://creators.vrchat.com/worlds/udon/networking/network-components/

What is explicitly *not* an anchor:

- **`isMaster`.** "Should not be used as a way to gate access." The master changes
  whenever the current one leaves, crashes or is suspended (headset off for a minute),
  and the next master is picked server-side. Whoever outlasts the room becomes master,
  which is the "crash the master" takeover pattern.
  https://creators.vrchat.com/worlds/udon/networking/ownership/
- **Object ownership.** Anyone may call `SetOwner`; `OnOwnershipRequest` is the only
  veto and it runs on both the requester and the owner, so a modified client that skips
  its own copy can create an ownership desync. When an owner leaves, the master simply
  inherits the object without any request.
  https://feedback.vrchat.com/bug-reports/p/onownershiprequest-disagreement-causes-ownership-desync-that-does-not-resolve
- **Display names as identity.** Udon sees no account id, only `displayName` and the
  per-instance `playerId`. Names are unique, 4-15 characters, changeable every 90 days
  (30 with VRC+), and VRChat's text sanitizer replaces "." with U+2024. Homoglyph
  look-alikes are possible.
  https://creators.vrchat.com/worlds/udon/players/getting-players/

## What a modified client can do

- Call any `[NetworkCallable]` method, or any public method whose name does not start
  with `_`, on any behaviour, with any parameters.
- Request ownership of any object and then write its synced variables.
- Flood events (the server rate-limits per `maxEventsPerSecond`, default 5, max 100;
  over-limit events queue rather than drop).
- Write arbitrary values into its own PlayerData.
- Crash another player's client, which makes `isMaster` move.

It cannot forge `CallingPlayer`, write another player's PlayerData or make another
client see a different display name.

## Threats and mitigations

| Threat | Mitigation | Where |
|---|---|---|
| Forged "set ingress / disable / whitelist" event | The six `Net*` methods (ingress, enabled, master list, ingress list, phone, state) are the only remotely callable members; each authorizes `CallingPlayer`: instance owner, or master with the toggle on and the name whitelisted. Anything else is dropped. | every receiver |
| Forged "set phone" or "list ingress" event | `NetSetPhone` authorizes the caller like `NetSetIngress`; `NetWhitelistIngress` like the master list (instance owner only). The phone role seats a client in the VR Phone's station and names it as the phone; it carries no MQTT trust, relayed data is still accepted from the ingress only. A name listed or set before that player joins grants nothing until the account with exactly that display name is present (names are unique on VRChat). | every receiver |
| A saved list applied by someone who is not the owner | `OnPlayerRestored` applies PlayerData only for the local player while `isInstanceOwner` and only while no validated state exists (the owner starting the instance); the restore then goes out as a normal change (`NetState` from the authority). PlayerData is per player and written by that player's own client only. | design |
| A whitelisted master promotes other masters | Only the instance owner may add or remove runtime whitelist entries (`_u_CanWhitelist`). | every receiver |
| Forged MQTT relay from a player who is not the bridge | Receivers call `mqttManager._u_IsIngressPlayer(NetworkCalling.CallingPlayer)` and drop the event otherwise. The ingress is resolved to a `playerId`, so a same-looking name cannot pass. | every receiver (consumers) |
| Local helper methods triggered remotely | Everything local-only is `_u_` prefixed. Requests apply locally after the local check and go to `Others`, so no receiver path ever has to trust a missing caller. | code |
| Ownership theft of the security object | `OnOwnershipRequest` refuses non-managers; the authority re-takes the object after a transfer to a non-manager; the snapshot is applied only while the object's owner may manage. | every client, identical logic |
| Stale or replayed state | Sequence number plus the changer's `playerId` as tie-break on every change and snapshot. | sender + receiver |
| Event flood | `maxEventsPerSecond: 5` on every `Net*` method, no allocations before the authorization check. | code |
| Exception DoS (an exception halts the behaviour for the session) | Bounded strings (names 32 units, 8 runtime masters), `IndexOf`/`Substring` with checked bounds, no `Split`, no unguarded parse. | code |
| Public or Group instance: nobody is instance owner | Automatic selection (the whitelisted player present longest) or a whitelisted master when the toggle is on. Default toggle OFF = owner only = nobody manages there. | editor (toggle) |
| Instance owner leaves | The object passes to the master; the snapshot is ignored until a manager owns it again; present players keep their validated state, late joiners start from the defaults. | runtime |
| Look-alike or sanitized names | Names compared trimmed with U+2024 undone; the inspector warns about invisible characters, duplicates and stray spaces; copy names from vrchat.com. | editor |
| Escalation over MQTT | No security command exists on the broker side. The bridge client (the ingress) can never change who the ingress is. Panels publish only hashes, never names. | design |
| Block lists | None. The lists are allow lists, as the Creator Guidelines require ("allow list" permitted, "static or dynamic block list" forbidden). | design |

## What the model does not cover

- A compromised **instance owner** or a compromised **whitelisted master**: they are the
  root of trust by definition.
- The **bridge host**: the ingress player's machine runs the helper and holds the broker
  credentials. MQTT payloads are trusted as far as the broker's ACLs trust that account.
- **Sender-side rate limits**: a legitimate but spammy world can still clog its own
  client's queue (`Networking.IsClogged` is checked before every send).
- **ClientSim**: it does not emulate `CallingPlayer`, so the receiver paths cannot be
  exercised in the editor; the local request paths can (`_EDITOR_TEST`).

## Further reading

- Networking events and rate limits: https://creators.vrchat.com/worlds/udon/networking/events/
- Ownership: https://creators.vrchat.com/worlds/udon/networking/ownership/
- Network components, `isInstanceOwner`, `isMaster`: https://creators.vrchat.com/worlds/udon/networking/network-components/
- SDK 3.8.1 (Network Calling): https://creators.vrchat.com/releases/release-3-8-1/
- Display names: https://help.vrchat.com/hc/en-us/articles/1500002248601-I-d-like-to-change-my-name
- Creator Guidelines (allow lists): https://hello.vrchat.com/creator-guidelines
- Udon halts on exceptions: https://creators.vrchat.com/worlds/udon/debugging-udon-projects/
- *Community:* Udon defenses against malicious users (hai-vr): https://hai-vr.notion.site/Udon-Defenses-against-malicious-users-a5b1ce6cceba4d0ba5ad68f314f0bf5a
- *Community:* VRC-Secure-Networking (DrBlackRat): https://github.com/DrBlackRat/VRC-Secure-Networking
