# TODO — OTTLabsMCP integration fixes (belongs in THIS repo)

Handoff from the OTTLabsMCP gap audits (see `docs/mcp-feature-gaps.md` in the
OTTLabsMCP repo, sections dated 2026-07-24/25). Everything MCP-side is shipped;
these two items need changes to **UdonMQTT editor code**, so they live here.

## 1. `ott/mqtt_driver_publish` is broken — reflection target gone

The MCP handler reflects for a `Publish` method on `UdonMQTTEditorDriver` that
no longer exists (publishing moved inline into the log-driven `PUB`/`PUBR` path
and the Test Publish window GUI). Every call returns
`"Publish method not found on UdonMQTTEditorDriver"` even while the driver is
connected. Verified in play mode on Cyrus, 2026-07-24.

**Fix here:** factor the Test Publish button body into an
`internal static Publish(string topic, string payload, bool retain)` on
`UdonMQTTEditorDriver`. The MCP handler already looks for `Publish` by name and
will pick it up unchanged.

**Also add while in there:** expose the driver's *"Publish (no connection)"*
simulate route — route a payload to every connection ID whose subscription
filter matches, via `FrameData` + `SendRecordToWorld` — as one static method,
e.g. `internal static int Simulate(string topic, string payload)` (returns how
many connections matched). That path is byte-identical to a received broker
message including TB2 framing and needs no broker. The MCP side will then add
`ott/mqtt_driver_simulate { topic, payload }` on top of it.

Working MCP workaround meanwhile (connection ID from the `Subscribed id=N ...`
log line):

```
POST /editor/invoke_static { "type": "UdonMQTTEditorDriver", "method": "FrameData",
                             "args": [<id>, "t0,0,0,0,0,0;"] }        -> result.value
POST /editor/invoke_static { "type": "UdonMQTTEditorDriver", "method": "SendRecordToWorld",
                             "args": ["<result.value>"] }
```

## 2. `ott/mqtt_manager_inject` schema/docs drift + TB2 generalization

MCP's CLAUDE.md documents `{ "topic", "payload" }`; the OpenAPI schema declares
a single required `json` string; the handler reflects into `UdonMQTTManager`.
At least one of the three is stale — and with the ecosystem on TB2 records, the
inject path should accept an arbitrary **string payload + topic**, routed
through the manager's subscription table (same semantics as the driver simulate
route above), not a "JSON payload".

**Fix here:** give `UdonMQTTManager` (or its editor helper) a stable
`internal static`/instance method with the `(string topic, string payload)`
signature for editor-side injection; then the MCP handler + schema + docs get
aligned to it in the OTTLabsMCP repo.

---

When both methods exist, ping the OTTLabsMCP side: update
`OTTLabsMCPOTTHandlers.cs` (`MQTTEditorDriverPublish`, `MQTTManagerInjectJson`),
add `ott/mqtt_driver_simulate`, fix the `ott/mqtt_manager_inject` schema in
`OTTLabsMCPToolsRegistry.cs`, and update CLAUDE.md.
