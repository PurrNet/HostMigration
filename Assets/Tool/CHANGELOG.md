# 1.0.0-preview.2 (2026-08-23)

### Bug Fixes

* use PurrNet's correlated disconnect and bounded transition APIs
* track and replicate the authoritative host player across repeated migrations
* add READY/COMMIT/ABORT graceful handoff with private post-READY authorization
* reject graceful PREPARE/READY across mismatched host-migration protocols or application/package/content contracts
* gate graceful host nominees on the authenticated roster and complete registered-scene loading, with a final pre-COMMIT recheck
* ignore unassigned private scenes when checking a nominee while still requiring every public and assigned scene
* authenticate relay state, fence idempotent claims, and activate only after full PurrNet readiness
* converge divergent clients on active relay generations with expired-lease CAS recovery
* preserve and reconcile indeterminate distributed activation instead of tearing down a possible host
* recover partial COMMIT, expired-grant, empty-snapshot, and post-claim readiness failures through relay authority
* fence stale repeated PREPARE terms and use POST for relay authorization/claim mutations
* reject relay claims that omit the complete host connection capability or return invalid ports
* validate relay migration base URLs without imposing a transport policy on trusted co-op deployments
* keep relay activation descriptors on PurrTransport instead of leaking provider DTOs through PurrNet's generic contract
* bind authenticated relay state and claim responses to the originally requested room
* exclude bots from election/readiness and publish host terms only after successful activation
* bound relay and adapter work, await transition rollback, and guarantee correlated cleanup
* add automatic PurrTransport configuration plus completion, failure, and abort integration events
* scope scene reconciliation by relay incarnation plus authoritative host term
* retain compatible Unity scenes in place and carry their authoritative active-scene selection
* reconcile scene manifests availability-first by staging missing Single bases Additive, retaining
  the local physical world, and replacing only incompatible network roots
* transactionally adopt a unique pristine preloaded build scene without replaying public scene lifecycle
* carry the leaving host's player roster through graceful PREPARE as best-effort continuity input
* generate and preserve a transport-neutral session ID so direct/custom migrations reconcile without adapter ceremony
* replicate an opaque PlayerID-to-peer-endpoint directory and auto-adapt Steam/custom peer transports
* make graceful application compatibility explicit and optional instead of inferring build/package versions
* treat the promoted peer's retained roster as reality, admit unrelated joins, and automatically reconcile peers that remain absent after one migration-timeout grace period
* abort graceful COMMIT when private authorization no longer matches the preflight incarnation and host term

# 1.0.0-preview.1 (2026-06-20)


### Bug Fixes

* first attempt at the orchestration ([6bd4edf](https://github.com/PurrNet/HostMigration/commit/6bd4edfb9d42f7f2d2e1e8282082114d16407bc5))
