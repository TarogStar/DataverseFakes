# Changelog

All notable changes to this project will be documented in this file.

## [1.5.0] - 2026-12-14

### Added
- **Plugin steps with images and configuration** - `RegisterPluginStep<TPlugin>(PluginStepRegistration)` (and
  an overload taking a plugin factory) registers a step as in Dataverse: table, stage, mode, rank, filtering
  attributes, unsecure and secure configuration, and named images (`PluginStepImage`: pre, post or both,
  optionally limited to some attributes). The plugin receives exactly the registered images and is created
  through its `(string, string)` or `(string)` constructor with the configuration. Image registrations
  Dataverse rejects are rejected. Existing `RegisterPluginStep` overloads are unchanged.
- **ParentContext and Depth as in Dataverse** - every pipeline step gets the ParentContext chain and Depth a
  live org gives it (verified against a live Dataverse org, December 2026).
  A Create / Update / Delete step's parent is its operation at stage 30, except at stage 10: a pre-validation
  step runs before that level exists, so its parent is the operation's caller (none for a client's request,
  the bulk message at stage 10 for a bulk record, the calling step for a plugin's call) and its inputs are the
  request's own (`FromSandbox` for a plugin's call, `ConcurrencyBehavior` for an Update or Delete request).
  Upsert, ExecuteTransaction and UpsertMultiple add their own level above it, and each record of a bulk request
  hangs under the bulk message at the step's stage. What a plugin does through the service runs at Depth + 1
  under the plugin's context; what an asynchronous plugin does has no ParentContext, and what a pre-validation
  step inside a transaction does hangs under that step's parent. An Upsert a synchronous plugin sends adds no
  Upsert level and runs at the plugin's depth. The records of a deep insert and the child Update of a 1:N
  Associate / Disassociate also run one level deeper. A cascade delete's records hang under the parent delete.
  Contexts of one request share a `CorrelationId`.
- **Create / CreateMultiple, Update / UpdateMultiple and Delete / DeleteMultiple share one pipeline** - a step
  registered on a bulk message runs for single requests too (one record in `Targets`), and once per bulk request.
  At each stage the steps of both messages run by rank, the lower first (verified against a live Dataverse org).
  At equal rank Dataverse does not guarantee which message's step runs first (it varied between runs); the fake
  runs the request's own message first, which code should not depend on. Bulk steps get their
  images in `IPluginExecutionContext4.PreEntityImagesCollection` / `PostEntityImagesCollection`, which the
  plugin context now exposes. Record steps get them there as well (one entry).
- **Steps on SetStateDynamicEntity, Assign, Associate and Disassociate run** - with no ParentContext, as in
  Dataverse; started by a plugin, they have the plugin's context. `SetState` runs the
  `SetStateDynamicEntity` steps (not steps registered on `SetState`). An Update that sends `statecode`
  (changed or not) also runs them, one level deeper. The Update a `SetState` or `Assign` makes hangs
  directly under that message. Operations a plugin starts get a `FromSandbox` input. Steps of one operation
  share `SharedVariables`, and a post-operation Create step gets the new `id` in `OutputParameters`.
- **Depth limit** - a chain that would run deeper than 12 fails with `SdkCorrelationTokenDepthTooHigh`
  (0x80044182), the "infinite loop" fault, instead of recursing until the test process crashes.
- **1:N Disassociate** - clears the child's lookup (previously only N:N relationships were supported).
- **UpsertMultiple matches alternate keys** - a record addressed by `KeyAttributes` updates the existing
  record instead of creating a duplicate, as `Upsert` already did.

- **Asynchronous step chains as in Dataverse** - every ParentContext level of an asynchronous step takes the
  step's message, asynchronous mode, depth and record id (a bulk record's step sees `Create/40 <- Create/30`).
  One failing asynchronous step no longer stops the next one on the same record.
- **`ConcurrencyBehavior` input** - on an SDK Update's steps and stage-30 level, a Delete's level and stage-10 steps, and an
  UpdateMultiple's levels and bulk steps; not on writes the platform makes (bulk records, Assign, SetState).
- **Assign and SetStateDynamicEntity steps get their registered images** and share `SharedVariables`.
- **`RetrieveCurrentOrganization` returns `OrganizationId`**, the organization `WhoAmI` reports.

### Fixed
- **Optimistic concurrency faults match a live org** - Update and Delete with `IfRowVersionMatches` fault with
  `ConcurrencyVersionMismatch` (0x80060882) for a stale RowVersion and `ConcurrencyVersionNotProvided`
  (0x80060883, "The RowVersion property must be provided when the value of ConcurrencyBehavior is
  IfVersionMatches.") when none is given. Delete now checks the version at all (it ignored it), before the
  cascades and pre-operation steps. A RowVersion that is not a number is a mismatch (it read as version 0).
- **`UpdateMultiple` honours `IfRowVersionMatches` on standard tables** (verified against a live Dataverse org):
  a stale target fails the whole request with 0x80060882, a target without a `RowVersion` with 0x80060883, and
  nothing is updated. It ignored `RowVersion`. The fault reaches the caller unwrapped.
- **Retrieved records carry `RowVersion`** - `Retrieve` and `RetrieveMultiple` (QueryExpression, FetchXML)
  set `Entity.RowVersion` to the stored version number, as a live org does.
- **Mixed UpsertMultiple runs stage by stage** - its creates and updates go through pre-validation,
  pre-operation, the writes and post-operation together, so an update's pre-operation step no longer sees
  the new records, and rejecting it stores nothing even without transaction simulation.
- **A bulk create naming the same id or alternate key twice stores nothing** (also without transaction
  simulation). A `CreateMultiple` or `UpsertMultiple` naming one new id twice faults with `DuplicateRecord`
  (0x80040237), "Cannot insert duplicate key.", as probed live (it threw `InvalidOperationException`).
- **Creating a record whose id already exists** runs its pre-validation and pre-operation steps, then faults with
  `DuplicateRecord` (0x80040237), "Cannot insert duplicate key." (verified against a live Dataverse org). A single
  Create threw `InvalidOperationException` before any step; a `CreateMultiple` (either position) faulted with
  code 0 and now stores nothing. An elastic `CreateMultiple` still partly succeeds with 409. A single Create on an
  elastic table runs its stage-10 and stage-20 steps, then faults with 0x80048D08 and the storage's HTTP 409 text,
  storing nothing (it threw `InvalidOperationException` before any step).
- **A DeleteMultiple with the `ConcurrencyBehavior` parameter is rejected** (verified against a live Dataverse
  org) - 0x80040315, "Unrecognized request parameter: ConcurrencyBehavior", before any step runs, deleting
  nothing. The parameter was ignored. The fake rejects it whatever its value, on any table.
- **A DeleteMultiple's first target decides** (verified against a live Dataverse org) - the steps of the first
  target's table run for every target: the DeleteMultiple stage-10 steps (input `Targets`, no ParentContext at the
  top level) first, then each target's Delete stage-10 steps under DeleteMultiple at stage 10. When the first
  target is on an elastic table, a target of a standard table counts as not found (404 in `BulkApiErrorDetails`,
  0x80048D02 "DeleteMultiple failed to Delete all entities (404).") and the elastic records are deleted; it used to
  delete the standard record too. On an elastic table the DeleteMultiple stage-20 and stage-40 steps then run
  (no ParentContext, outside any transaction, input `Targets`), before the records' own; on a standard table the
  request fails after stage 10 and they do not run.
- **A single Delete runs the DeleteMultiple steps** (verified against a live Dataverse org), input `Targets` (the
  one record), by rank with the Delete steps. At stage 10 they have no ParentContext and carry
  `ConcurrencyBehavior`, as a Delete stage-10 step now does. At stages 20 and 40, on a standard table, their parent
  is the Delete's stage-30 level and they run in the transaction; on an elastic table they have no parent, carry
  `ConcurrencyBehavior` and are not in a transaction.
- **A cascade runs no pre-validation step of the records it deletes** (verified against a live Dataverse org): their
  Delete stage-20 and stage-40 steps run, inside the transaction, under the parent's Delete at stage 30.
- **A single Create taking an existing record's alternate key value runs its pre-validation and pre-operation
  steps first** (verified against a live Dataverse org), then faults with 0x80060892; no post-operation step runs.
  It was rejected before any step.
- **`IsInTransaction` as in Dataverse** (verified against a live Dataverse org) - a pre-validation step's context
  reports whether its operation runs inside a transaction: false for a client's request, an `ExecuteMultiple`
  item, a bulk request's records and what an asynchronous or top-level pre-validation step sends; true for what a
  synchronous stage-20 or stage-40 step sends, inside an `ExecuteTransaction`, and for the records `QualifyLead`
  writes. Stage-20 and synchronous stage-40 steps report true, asynchronous steps false, as before.
  `XrmFakedPluginExecutionContext.IsInTransaction` can now be set (it is calculated from the stage and mode
  until it is).
- **An UpdateMultiple naming a record twice runs the Update steps for both targets and writes both**, and no
  fault (the last target's values were stored, steps ran once). Dataverse documents no order for repeated
  targets; every live probe so far (four) fits "the
  later target is written first, the earlier last": the earlier target's value for a shared column, plus a
  column only the later one sets. The fake writes repeats in that order; this is what a live org did, not a
  guarantee, so don't depend on it. An UpsertMultiple naming an existing record twice updates it once, with the
  first target's values (probed).
- **An elastic UpdateMultiple naming a record twice partly succeeds** - as probed:
  the first target is written, the repeat is not, no post-operation step runs, and the request faults with
  0x80048D09 (new `ErrorCodes.IsvAbortedPreconditionFailed`), "UpdateMultiple failed to Update all entities
  (412).", `BulkApiErrorDetails` giving 200 for the first target and 412 for the repeat. It used to drop the
  repeat silently.
- **Elastic writes with a stale RowVersion fail with 412** (verified against a live Dataverse org): an
  `UpdateMultiple` with `ConcurrencyBehavior.IfRowVersionMatches` updates the current targets and faults with
  0x80048D09, "UpdateMultiple failed to Update all entities (412).", `BulkApiErrorDetails` giving 412 for each
  stale target (no post-operation step runs); it used to ignore `RowVersion`. A target without a `RowVersion`
  is not checked and is updated. A single elastic `Update` faults with 0x80048D09 and the storage's full HTTP 412
  response text as live (first sentence, blank line, `Status: 412`, `Response: `, the JSON body with its details;
  ErrorDetails `OperationStatus`, `SubErrorCode`, `Plugin.PluginTrace`) instead of 0x80060882, and one
  without a `RowVersion` succeeds. Elastic `RowVersion`s stay numbers in the fake (live they are ETag-style strings).
- **A number outside its column's `MinValue` / `MaxValue` is rejected** - a Create / Update (single or bulk,
  not an elastic UpsertMultiple) fails the whole request, on standard and elastic tables alike (verified
  against a live Dataverse org, December 2026):
  - whole number: 0x8004432F (`IntegerValueOutOfRange`), "A validation error occurred. The value {value} of
    '{column}' on record of type '{table}' is outside the valid range. Minimum Value: {min}, Maximum value:
    {max}";
  - decimal, float and currency: 0x80044330 (`DecimalValueOutOfRange`), "A validation error occurred for
    {table}.{column}. The value {value} of type {type} is outside the valid range({min} to {max})." with
    {type} `System.Decimal`, `System.Double` or `Microsoft.Xrm.Sdk.Money` (the Money's `Value` is shown) and
    the bounds without trailing zeros (`0 to 10`);
  - big integer columns are never range checked (their range is the full 64-bit range).
- **Elastic tables do not check lookups** - a lookup to a record that does not exist is accepted on Create and
  Update of an elastic table, as probed, even with `ValidateReferences` (the org has
  no such switch). A reference by alternate key is still resolved.
- **A step failing in an elastic DeleteMultiple** faults with the step's own fault, 0x80040265 (`IsvAborted`)
  and its message; nothing is deleted and the steps of later records do not run, as probed. It threw the plugin's `InvalidPluginExecutionException`.
- **A column validation fault from a bulk request reaches the caller unchanged** - a too-long text in a
  `CreateMultiple` gives the single Create's fault (its detail message was prefixed "CreateMultiple operation
  failed: "), as probed.
- **Bulk request faults keep the inner fault's `ErrorCode`** (they reported 0).
- **Asynchronous steps never undo or pre-empt a request's writes** - with or without transaction simulation, those
  queued anywhere in a request (single or bulk, its steps' own service calls included) run once its synchronous
  work has finished, outside its undo scope, with the ParentContext and Depth they were queued with, and not at
  all when it fails. An exception one throws still reaches the caller, after the request's data is committed.
  So a failing asynchronous step of an elastic `DeleteMultiple` no longer restores the deleted
  records or skips later records' post-operation steps, and an Update sending `statecode` runs its asynchronous
  `SetStateDynamicEntity` steps after its synchronous post-operation steps.
- **Writes that stay when the request fails keep their asynchronous steps** - what a top-level pre-validation step
  writes (it runs outside the transaction) and the side writes of an elastic bulk request that partly failed (it
  has no transaction) stay, so their asynchronous steps run once the request has finished, whether it succeeded
  or failed, before its own fault reaches the caller. Those of a pre-validation step's writes ran inside the step,
  where one failing aborted the main operation; those of an elastic bulk request's side writes were dropped.
- **Top-level pre-validation steps run outside the transaction** (verified against a live Dataverse org), with
  transaction simulation and in a bulk request's all-or-nothing undo: what the stage-10 steps of a top-level
  operation write stays when the operation fails later (or when the step itself throws after writing), and a
  failed write they catch does not doom the request. The row is locked after them (a Create's too, see below).
  An operation is top-level when no transaction is open on its call path, not when it runs at Depth 1: a
  client's request, each record of a top-level bulk request, an `ExecuteMultiple` item, and what an asynchronous
  plugin or a top-level pre-validation step sends (Depth 2). Stage-10 steps of an operation a synchronous
  stage-20 or stage-40 step starts, and those of an `ExecuteTransaction`'s requests, run inside the transaction.
- **The records a message writes as part of its own work are not top-level operations** (verified against a live
  Dataverse org for `QualifyLead`, `CloseIncident` and `WinOpportunity`) - its records run at Depth 2 under a
  stage-30 level at Depth 2 named after the platform message (`QualifyLead`, `Close`, `Win`), with the record the
  message is about as primary entity and the request's inputs (`Win` adds `Caller`), inside its transaction:
  their pre-validation steps see what the request wrote before, and everything rolls back with it. A state change
  such a message makes runs one level deeper: its SetStateDynamicEntity steps under a copy of the message's level
  at Depth 3, its Update under its own Update level under that copy (no SetState steps run). The fake treats the
  writes of `WinQuote` and `CloseQuote` (as `Win` and `Close`), `LoseOpportunity` (as `Lose`), `ReviseQuote`,
  `BulkDelete`, `ExecuteAsync`, `AddListMembers`, `AddMemberList`, `NavigateToNextEntity` and of custom executors
  (`AddFakeMessageExecutor`, `AddGenericFakeMessageExecutor`) the same way (unverified). They ran at Depth 1 outside the transaction: such a step did not see
  what the request had written, waited for a record the request had written until `LockTimeout` (the request is
  on the same thread), and what it wrote survived the request's rollback.
- **A Create locks its row after its pre-validation steps**, as Update and Delete do: a top-level stage-10 step
  writing the record an existing id names no longer waits for the Create until `LockTimeout`; its write stays
  and the Create faults with 0x80040237. Without transaction simulation a failing `CreateMultiple` no longer puts
  back a record as it was before such a step's update of it.
- **A failed bulk request no longer undoes another caller's write** - without a transaction (an elastic bulk
  request, or any bulk request without transaction simulation) the undo of a record is recorded as the request
  writes it, under its row lock, not when the record's pre-operation steps start: a request failing in between
  put back the version it had seen, erasing a write another caller had committed meanwhile.
- **`UpsertMultiple` updates the record a target's alternate key resolved to** when it chose to update, as
  `Upsert` does: a key moved in between (by a pre-validation step, say) no longer redirects the update to another
  record.
- **An elastic `DeleteMultiple` takes each record's row lock** (with transaction simulation): a record another
  transaction is writing is waited for, instead of removed under it and brought back by that transaction's
  rollback. An elastic `UpdateMultiple` whose record is deleted before it is written reports it as not found
  (404) instead of writing to a row no longer stored.
- **`IfRowVersionMatches` is checked after the pre-validation steps** (verified against a live Dataverse org) - a
  standard table's Update and UpdateMultiple run their (per-record Update) stage-10 steps, then check the
  RowVersion (0x80060882 / 0x80060883), then run stage 20: a stale version runs no pre-operation step, and a
  failing stage-10 step's fault wins. The single Update checked before any step, UpdateMultiple after pre-operation.
  A standard single Delete checks the same way (after stage 10, before the cascades and stage 20; it checked before
  any step). On an elastic table a single Update or Delete runs its stage-10 and stage-20 steps, then checks: a
  stale RowVersion (for a Delete a missing one too) faults with 0x80048D09 (412) and nothing is written.
- **Assign's step images are ordinary reads** - with transaction simulation they no longer show another
  transaction's uncommitted change of the record.
- **An elastic UpdateMultiple's RowVersion check and write are one step** - with transaction simulation two
  concurrent calls with the same RowVersion can no longer both write the record: the second waits for the
  record's row lock and fails it with 412. The request stays non-transactional.
- **Bulk requests on elastic tables behave as probed live**:
  no stage-30 levels (single Create/Update steps have no ParentContext; bulk record steps only the bulk message
  at their stage); every record's pre-stage steps run before any write and a step or validation failure stores
  nothing; a write failure leaves the other records written, runs no post-operation step and faults with
  0x80048D08 "CreateMultiple failed to Create all entities (409)." / 0x80048D02 "DeleteMultiple failed to Delete
  all entities (404)." (new `ErrorCodes.IsvAbortedConflict` / `IsvAbortedNotFound`) and
  `Plugin.BulkApiErrorDetails` listing every record (200/409/404); `UpdateMultiple` with a missing id updates
  nothing and faults with 0x80048D02 and the HTTP 404 text (its "Item with Id" line approximate);
  `UpsertMultiple` runs no Create, CreateMultiple, Update or UpdateMultiple steps and no column validation;
  `DeleteMultiple` runs every record's pre steps first (a missing id's too) under `DeleteMultiple` at the
  step's stage, and no post-operation step when an id is missing; a single Delete's steps carry
  `ConcurrencyBehavior`. No other write failure was found on a live org (a lookup to a missing record is
  accepted); should one occur, the fake reports it with status 400.
- **A bulk request taking an existing record's alternate key values runs every record's pre steps first** -
  the pre-validation and pre-operation steps of every record, the duplicate's too, run before the SQL
  unique-constraint fault, as probed; it was rejected before any step.
- **An asynchronous step on CreateMultiple / UpdateMultiple** gets the rebuilt chain for a bulk request too
  (every level its message, empty record id). Its levels keep `Targets`: as probed,
  an asynchronous UpdateMultiple or CreateMultiple step's parent keeps it, and so do the levels under an
  UpsertMultiple; only the levels above a record's own asynchronous steps drop it.
- **What an asynchronous plugin sends has no ParentContext** (verified against a live Dataverse org, for a Create and
  an Assign) - its operations run one level deeper with no parent, outside any transaction, with `FromSandbox`;
  they hung under the asynchronous step's context.
- **The records a plugin run with a hand-built context writes** see that context with the primary entity
  taken from its `Target`, as the plugin itself does.
- **`Retrieve` takes `RowVersion` from the copy its values come from**, so a concurrent update without
  transactions cannot pair old values with a new version.
- **Assign / SetState store what their pre-steps put in `Assignee` / `State` / `Status`.**
- **Assigning a record to its current owner no longer reassigns its children.**
- **A pre-image on a CreateMultiple step is rejected** ("Message CreateMultiple does not support this
  image type."), as in Dataverse.
- **Associate / Disassociate steps see primary entity `none`** and an empty id, not the target's.
- **Bulk steps cannot change the caller's related records** (deep-insert `RelatedEntities` are copied).
- **Images leave out the formatted values of attributes they exclude.**
- **A step filtered by an early-bound type code runs for late-bound targets** (e.g. the Update an Assign makes).
- **Not-found faults carry Dataverse's error code** - Update, Delete, reference validation, Associate and
  PickFromQueue fault with `ObjectDoesNotExist` (0x80040217) for a missing record, as Retrieve already did;
  addressing a record by an alternate key that matches nothing faults with `RecordNotFoundByEntityKey`
  (0x80060891). Messages are unchanged. Associate's missing-record error is now a
  `FaultException<OrganizationServiceFault>` instead of a plain `Exception`.
- **Delete steps fire for late-bound tables** - a step registered for a table without a proxy class now runs
  on Delete, as it already did on Create and Update. Note that a Delete step registered without a table
  (which matches every table) now also runs when a late-bound record is deleted.
- **Records the platform writes as part of another message run no Create / Delete steps** - the N:N
  intersect row of `Associate` / `Disassociate`, and the team memberships, access teams and shares of
  `AddMembersTeam` / `RemoveMembersTeam` / `AddUserToRecordTeam` / `RemoveUserFromRecordTeam`, as in
  Dataverse. Queue items keep their steps: `AddToQueue`'s Create steps and `RemoveFromQueue` /
  `PickFromQueue`'s Delete (or Update) steps run with that message's context as `ParentContext`.
- **Bulk requests validate every record before storing any** - CreateMultiple, UpdateMultiple and
  UpsertMultiple start every record (validation and pre-operation steps) before writing, also without
  transaction simulation. Previously, without it, records before a failing one stayed written.
- **Upsert with an id on a table the fake has not seen** no longer faults with "The entity logical name
  ... is not valid"; the alternate-key lookup now runs only for a target addressed by its keys.
- **A failed call inside a transaction dooms it** (`UseTransactionSimulation`) - when a plugin catches a
  failing service call (or a deadlock) and carries on, the whole call still rolls back and faults with
  0x8009000C ("ISV code reduced the open transaction count. ...", new `ErrorCodes.IsvCodeReducedOpenTransactionCount`),
  as a live org does. A caught failed `service.Retrieve` (missing id) does not doom it, as live; nor does a
  caught failed read sent through `Execute` (the read-only messages the fake implements: `Retrieve`,
  `RetrieveMultiple` and the other `Retrieve*` executors, `ExecuteFetch`, `FetchXmlToQueryExpression`,
  `InitializeFrom`, `UtcTimeFromLocalTime`, `WhoAmI`), nor a request the fake does not implement
  (`PullRequestException`).
- **Access rights roll back with the transaction** - `GrantAccess`, `ModifyAccess`, `RevokeAccess` and the
  access-team share of `AddUserToRecordTeam` / `RemoveUserFromRecordTeam` are undone on rollback.
- **Delete's pre-validation steps run before the cascades**, so they still see the children (as Microsoft
  documents) and rejecting the delete there leaves them untouched. Cascades still run before pre-operation.
- **A cascade skips a child that moved to another parent** meanwhile; it locks and re-reads each child first.
- **`IfRowVersionMatches` checks a target addressed by alternate key** against the record the key names;
  previously the check was skipped.
  The record checked is the one written, and a key that matches nothing fails at once with
  `RecordNotFoundByEntityKey`, so a record another transaction commits meanwhile is never written unchecked.
  Its `RowVersion` is compared (it was dropped, so a matching version was rejected and a stale one could pass).
- **`DeleteRequest` honours `ConcurrencyBehavior.IfRowVersionMatches`** - a `Target.RowVersion` that is not the
  stored version (or none) faults as `UpdateRequest` does, before any cascade or pre-operation step runs;
  previously the record was deleted.
- **The assign cascade skips a child that moved to another parent** meanwhile (a step of an earlier child, say);
  it locks and re-reads each child first, as the delete cascade does.
- **`AccessRightsRepository` is thread-safe** - concurrent shares of one record (e.g. for different principals)
  no longer lose a grant or corrupt the repository.
- **A rolled-back share no longer erases another transaction's** (`UseTransactionSimulation`) - `GrantAccess`,
  `ModifyAccess`, `RevokeAccess` and the record-team shares lock the record/principal share until the
  transaction ends, so a second transaction changing the same share waits instead of being undone by the rollback.
- **Cascades match children by table and id** - a polymorphic lookup (customer, regarding) holding a record of
  another table with the parent's id is no longer deleted, unlinked or reassigned with the parent.
- **Deleting a missing record of a table known only from metadata** faults with `ObjectDoesNotExist`
  instead of "The entity logical name ... is not valid".
- **Keyed references count as the record they name in write checks** - with `ValidateReferences`, a lookup
  given by alternate key is resolved before the alternate-key uniqueness and hierarchy-loop checks.
- **Associate / Disassociate by an alternate key that matches nothing** fault with `RecordNotFoundByEntityKey`;
  with transactions simulated, a keyed endpoint another transaction is writing is waited for, as by id.
- **WinOpportunity / LoseOpportunity update only `statuscode`** instead of writing the whole record back.
- **A step changing the Target's Id cannot redirect a Delete or Update** to another record, an elastic
  `DeleteMultiple`'s included (it deleted the record the step named and changed the caller's request).
- **Bulk requests are all-or-nothing without transaction simulation too** - when a record of a CreateMultiple,
  UpdateMultiple or UpsertMultiple cannot be stored (e.g. two updates giving two records the same alternate
  key, or two creates whose lookups, given by alternate key, make the same key), the records stored before it
  are put back. A synchronous step failing puts them back too (asynchronous steps run after and undo
  nothing). The undo covers everything the request wrote, its steps' writes and deep-insert records included,
  undone last first; a nested bulk request that fails is undone on its own and its asynchronous steps do not run.
- **A 1:N Associate / Disassociate naming the child as `Target`** (and the parent as related record) updates
  the child's lookup; it used to update the parent. For a self-referencing relationship (account to account)
  `Relationship.PrimaryEntityRole` decides: `Referencing` makes the target the child.
- **A 1:N Associate with the parent given by alternate key stores the parent's id** in the child's lookup;
  without `ValidateReferences` it stored an empty id.
- **A deep insert creates the related records as the Create's pre-operation steps leave them** in
  `Target.RelatedEntities` (records they add or change); they were created from the caller's entity.
- **An asynchronous CreateMultiple / UpdateMultiple step on a single Create / Update** sees every
  ParentContext level as `CreateMultiple` / `UpdateMultiple` (its own message) instead of `Create` / `Update`;
  probed for CreateMultiple (`CreateMultiple/30`, input `Target`) and UpdateMultiple
  (`UpdateMultiple/30`, inputs `ConcurrencyBehavior` and `Target`).
- **Assign to an owner given by alternate key** resolves it: assigning to the current owner runs no Update,
  and another owner is stored by id.
- **An Update that sends `statecode`** gives its `SetStateDynamicEntity` steps the Update's images, and stores
  the `State` / `Status` their pre-steps set.
- **`ConcurrencyBehavior` is the request's own** - an `UpdateRequest` / `DeleteRequest` setting it (e.g.
  `AlwaysOverwrite`) shows that value to its steps and stage-30 level, not `Default`. So does an
  `UpdateMultipleRequest`, on its levels, its bulk steps and the levels its record steps hang under.
- **`WrapPluginExceptionsInFaults = false` gives the plugin's own exception from every request** -
  CreateMultiple / UpdateMultiple / UpsertMultiple / (elastic) DeleteMultiple rethrow it
  unchanged instead of wrapping it in a fault, and a step registered by type (`RegisterPluginStep<TPlugin>(message)`)
  throws it instead of a `TargetInvocationException`.
- **An exception the fake itself raises in a plugin's service call is not made a plugin fault** - e.g. "The
  entity logical name ... is not valid." reaches the caller unchanged, as without the plugin; only what the
  plugin code throws becomes the 0x80040265 / 0x80040224 fault.
- **`Plugin.ExceptionFromPluginExecute` names the plugin that ran** - the instance's type, not the registered
  type (which is `Microsoft.Xrm.Sdk.IPlugin` for `RegisterPluginStep<IPlugin>(registration, factory)`).
- **Asynchronous steps run independently in request-message-first order** - a failing asynchronous Create /
  Update step no longer stops the paired CreateMultiple / UpdateMultiple step, and without transaction
  simulation a bulk request's asynchronous steps run after all its synchronous ones, the bulk message's first.
- **Asynchronous Assign, SetStateDynamicEntity, Associate and Disassociate steps get the rebuilt asynchronous
  chain**, as Create / Update / Delete steps do.
- **A keyed `Upsert` of an existing record updates the record its key resolved to**, so a key moved by another
  transaction between the existence check and the update can no longer make the response name one record while
  another is updated.
- **Shares are isolated by transaction** (`UseTransactionSimulation`) - shares granted, modified or revoked in an
  open transaction are no longer visible to other callers' `RetrievePrincipalAccess` /
  `RetrieveSharedPrincipalsAndAccess`. They see the committed shares until commit, and never see them after a
  rollback. The writing transaction sees its own changes.
- **`Plugin.PluginTrace` on a plugin fault holds only that step's own trace**, with no output from a concurrent or
  nested step. The context's aggregate trace is unchanged.
- **A FetchXML `contain-values` / `not-contain-values` condition in the root filter that names a link-entity alias**
  (`entityname`) types its values from the linked table's metadata, so a multi-select column declared only on
  the linked table works.
- Added coverage that `UpdateMultiple` with `IfRowVersionMatches` reports a missing RowVersion (0x80060883) before
  a stale one in either order, writing nothing.

### Changed (behaviour)
- **BREAKING: DeleteMultiple on a standard table fails as in Dataverse** - only elastic tables support it. On a
  standard table it now faults with 0x8004023B (`ErrorCodes.InvalidOperation`), "DeleteMultiple has not yet been
  implemented", after its stage-10 steps (DeleteMultiple's, then each target's Delete), deleting nothing (verified
  against a live Dataverse org); it used to delete each record through `service.Delete`. The first target's table
  decides, and the `ConcurrencyBehavior` parameter's fault comes first. Migration: delete
  standard records one by one with `Delete`, batch them with `ExecuteMultiple`, or use `BulkDelete`, as on
  Dataverse. Elastic DeleteMultiple is unchanged.
- **BREAKING: a failing plugin step faults the service call as in Dataverse** - an exception a pipeline step
  throws reaches the caller as `FaultException<OrganizationServiceFault>` with `ErrorCode` 0x80040265
  (`IsvAborted`), the plugin's message unchanged (also in CreateMultiple / UpdateMultiple / DeleteMultiple,
  which no longer prefix it) and the `OperationStatus`, `SubErrorCode` and `Plugin.*` error details, as
  verified against a live Dataverse org. An `InvalidPluginExecutionException`'s own error code goes into
  `SubErrorCode` (the fault stays 0x80040265) and its `Status` into `OperationStatus`; any other exception
  faults with 0x80040224 (`IsvUnExpected`), its message and no error details. `ExecutePluginWith*` still
  throws the plugin's own exception. Migration: catch
  `FaultException<OrganizationServiceFault>` and check `Detail.ErrorCode` / `Detail.Message`, or set
  `XrmFakedContext.WrapPluginExceptionsInFaults = false` for the previous behaviour.
- **Text longer than its column's `MaxLength` is rejected** - a Create / Update (single or bulk) giving a
  string or memo column with a metadata `MaxLength` a longer value faults with 0x80044331
  (`StringLengthTooLong`), "A validation error occurred.  The length of the '{column}' attribute of the
  '{table}' entity exceeded the maximum allowed length of '{n}'.", as probed on an elastic UpdateMultiple
  (which fails as a whole) and on a standard table's single Create, CreateMultiple and single Update. An elastic UpsertMultiple does not check, as probed.
- **A hand-built plugin context keeps the primary entity it sets** - `ExecutePluginWith` fills
  `PrimaryEntityName` and `PrimaryEntityId` from `InputParameters["Target"]` only where the context leaves
  them empty (1.4.0 always took both from the Target).
- **Duplicate alternate-key values fault as live Dataverse does** (probed 2026-12-11):
  - single Create / Update: `DuplicateRecordEntityKey` with "Entity Key {table} {key} violated. A record with the
    same value for {columns} already exists. ...", using metadata display names (falling back to schema, then
    logical names). Several columns are joined with ", " (probed with a two-column key).
  - CreateMultiple / UpdateMultiple / UpsertMultiple: `CrmSQLUniqueIndexOrConstraintViolation` (0x80073002) with
    the SQL unique-index message, no longer wrapped as "X operation failed"; nothing is stored.
- **Bulk requests pass every fault through unchanged** - CreateMultiple / UpdateMultiple / UpsertMultiple no
  longer prefix a fault's `Detail.Message` with "X operation failed: " (e.g. `ObjectDoesNotExist` for a missing
  UpdateMultiple target now has the same message as a single Update). Exceptions that are not faults are still
  wrapped.
  - `AddAlternateKey`'s `keyDisplayName` is now the key's `DisplayName`.
- **Depth increases for operations a plugin starts**, including a plugin run directly with
  `ExecutePluginWith`. A plugin that returns early when `Depth > 1` stops running on its own service calls,
  as it would in Dataverse.
- **ParentContext is never null for Create / Update / Delete steps of stages 20 and 40** (it is their stage-30
  operation). A top-level pre-validation step has none (verified against a live Dataverse org).
- **Assigning a record to its current owner runs no Update** (Dataverse runs only the Assign steps).
- **UpsertMultiple runs its new and existing records stage by stage together** (new ones first at each
  stage); results keep the request's order.
- **Negative operators on a multi-select choice column match a live org** (verified against a live Dataverse
  org, December 2026). `ne` / `NotEqual` and `not-in` / `NotIn` include rows without a value. Surprisingly,
  `not-contain-values` / `DoesNotContainValues` returns every row - rows without a value, rows whose values
  exclude the listed ones and rows that contain them - so the fake now does the same (it used to exclude rows
  containing a listed value). Late-bound queries (QueryExpression and FetchXML) on a multi-select column now
  take its type from the initialized metadata, so `ne`, `in` and the contain-values operators compare option
  sets without proxy types.
- **Bulk requests and N:N intersect writes no longer go through `IOrganizationService.Create` / `Update`**
  for each record, with or without transaction simulation, so FakeItEasy overrides and call assertions on
  `service.Create` / `service.Update` do not see those writes.

## [1.4.0] - 2026-12-11

### Added
- **Transaction and row-lock simulation (opt-in)** - `XrmFakedContext.UseTransactionSimulation` makes each
  top-level service call, with its synchronous plugin pipeline, one transaction. Records it writes are
  locked (per record) until it ends and other writers wait; a failure rolls back everything it wrote.
  Reads never wait and see the last committed data; FetchXML `no-lock` sees uncommitted data. Constraint
  checks (alternate-key and id uniqueness, references, Restrict, hierarchy loops) wait like database
  constraints, so a concurrent duplicate fails once the first writer commits. Read, Upsert and duplicate-key
  behaviour was probed against a live organization. `LockTimeout` (default 30 s) turns an endless wait into
  a timeout fault, and a deadlock fails one of the two transactions. Asynchronous steps run after the
  commit. With the option on, `CreateMultiple` / `UpdateMultiple` / `UpsertMultiple` run every record's
  pre-operation steps before any record is written, as Dataverse does.
- **`RetrieveCurrentOrganizationRequest`** - returns an `OrganizationDetail` with web application,
  organization service and data service endpoints built from the new `XrmFakedContext.OrganizationUrl`
  (default `https://fakeorg.crm.dynamics.com/`).
- **Entity name columns accept an object type code** - an `eq` / `ne` / `in` / `not-in` condition on
  `sdkmessagefilter.primaryobjecttypecode` / `secondaryobjecttypecode`, or on any column whose metadata
  type is `EntityName`, matches whether the condition or the stored value holds the table's logical name
  or its `ObjectTypeCode` from the initialized metadata. FetchXML and QueryExpression.
- **FetchXML `no-lock`** is read into `QueryExpression.NoLock`; with transaction simulation on, a no-lock
  query returns uncommitted data.

### Changed
- **Duplicate alternate-key faults carry `DuplicateRecordEntityKey` (0x80060892)** as their error code, as
  Dataverse's do. The message is unchanged.
- **Late-bound tables with proxy types enabled** - `service.Create` no longer throws
  `Couldnt find reflected type` for a table without a proxy class when the table is known from
  initialized metadata or already holds records. A name known nowhere is still rejected. A table known
  only from metadata can also be queried before it has records.

### Security
- **Patched cryptography dependencies** - the `System.Security.Cryptography.Xml` pin moves from 8.0.4 to
  8.0.5, which also brings `System.Security.Cryptography.Pkcs` 8.0.2 on net10 (GHSA-7hqp-7c5m-4vq6,
  GHSA-c399-9853-6jmj, GHSA-r955-8q5j-3h83, GHSA-vrv5-2jg9-4mmr, GHSA-2fmv-rv2c-59x7, GHSA-846f-f764-76mx).
  The build is now free of warnings.

### Fixed
- **Plugin execution records and trace output under concurrent callers** - recording is now
  synchronized. `PluginExecutions` returns a snapshot instead of a live view of the list.

## [1.3.2] - 2026-10-05

Access team behavior now matches a live Dataverse org (verified against template-based access teams on
an opportunity).

### Fixed
- **Removing the last member deletes the access team** - `RemoveUserFromRecordTeam` now deletes the
  team and its `principalobjectaccess` share of the record when the last member leaves a system-managed
  access team (the kind `AddUserToRecordTeam` creates), as Dataverse does. The team and share are kept
  while other members remain; removing a non-member changes nothing; teams seeded without
  `systemmanaged` = true are never auto-deleted.
- **Direct shares survive access-team removal** - the record is now shared with the access team rather
  than with each member, so a user's direct share (e.g. via `GrantAccess`) is a separate entry and is no
  longer wiped when they are removed from the team. This removes the 1.3.1 known limitation.
- **`AccessRightsRepository.RetrievePrincipalAccess` includes team shares** - a user's effective access
  is the union of their own share and the shares of teams they are a member of.
- **`AccessTeamId` is returned** by both `AddUserToRecordTeam` and `RemoveUserFromRecordTeam`
  (`Guid.Empty` from Remove when the record has no access team yet).
- **Access teams and shares carry Dataverse's fields** - teams created by Add are named
  `{entity} {recordId}+{templateId}` and are `systemmanaged`; the share has `objecttypecode`,
  `principaltypecode` = `team` and `inheritedaccessrightsmask` = 0.
- **Strict id types** - `teammembership.teamid`/`systemuserid` and `principalobjectaccess.objectid`/
  `principalid` are read as `Guid`, their real Dataverse type (Uniqueidentifier). The 1.3.1 tolerance of
  `EntityReference` values is removed, so wrong-typed seed data fails instead of silently passing.

### Behavior changes
- Tests that seeded a user's access directly (`GrantAccessTo` the user) to stand in for access-team
  access, and expected `RemoveUserFromRecordTeam` to remove it, will now see the direct share kept. Seed
  the share on the team instead, or add the user with `AddUserToRecordTeam`.
- After removing the last member, the access team no longer exists; a later Add creates a new team.
- `RetrievePrincipalAccess` for a user who is a member of a team now includes that team's shares (as in
  Dataverse), so assertions of `None` or an exact mask for team members can change.
- `RetrieveSharedPrincipalsAndAccess` now lists the access team as the principal for access-team shares,
  rather than each member.
- `RetrievePrincipalAccess` reads `teammembership` rows to find a user's teams, so memberships seeded with
  `EntityReference` ids (not a valid Dataverse shape) now throw `InvalidCastException` there; seed
  `teamid` / `systemuserid` as `Guid`.

## [1.3.1] - 2026-10-04

### Fixed
- **Concurrent `RetrieveMultiple` / `Execute` returned another call's result** (#7) - the faked
  `IOrganizationService` passed results through a shared variable, so parallel calls on the same service
  could silently get a different query's (often empty) collection.
- **`RemoveUserFromRecordTeamRequest` reported as "not yet supported"** (#6) - the executor registered
  under its own type instead of the request type.
- **`RemoveUserFromRecordTeamRequest` could remove the wrong user** - the team membership lookup now
  matches on both team and user.
- **Record (access) teams are now per record** - `AddUserToRecordTeam` creates one team per record and
  template (`regardingobjectid`, `teamtype` = Access) instead of sharing a single team across every record
  using that template; `RemoveUserFromRecordTeam` targets the record's team. Teams seeded without
  `regardingobjectid` still match any record. Teams without a `teamtemplateid` no longer throw
  `KeyNotFoundException` during the lookup. **Behavior change:** tests that asserted a single `team` per
  template across several records, or seeded a team whose `regardingobjectid` points at a different
  record, will now see a separate team per record.
- **`AddUserToRecordTeam` is idempotent** - adding a user who is already on the record's team no longer
  creates a duplicate `teammembership`, and the team's `principalobjectaccess` share on the record is
  created once rather than once per Add.
- **`RemoveUserFromRecordTeam` only revokes team access** - it revokes the user's access only when it
  actually removed a membership, so a user who wasn't on the team keeps any direct share of the record.
  It also removes every matching membership (not just the first), and keeps the team's own share, which
  the team's other members still rely on. Known limitation: the fake tracks one access entry per user, so
  a user who was both directly shared and on the team loses the direct share too when removed.
  Membership and share lookups accept ids stored as either `Guid` or `EntityReference` (removed in 1.3.2).
- `AddUserToRecordTeam` / `RemoveUserFromRecordTeam` "User does not exist" errors now report the user id
  instead of the team template id.

### Changed
- Bumped `System.Security.Cryptography.Xml` 8.0.3 -> 8.0.4 (private, net10 leg; also pinned in the
  net10 test projects over the transitive 8.0.2 from Dataverse.Client) and `Microsoft.SourceLink.GitHub`
  8.0.0 -> 10.0.401 (build-only) to clear NU1902/NU1903 advisories. Neither is a consumer-facing
  dependency; the package's dependency list is unchanged from 1.3.0.
- Publish workflow now runs the net10 smoke and full test legs before pushing to NuGet, and fails fast
  if the pushed tag doesn't match `<Version>` in `DataverseFakes.csproj`.

## [1.3.0] - 2026-06-19

### Added
- **Metadata / OptionSet CRUD tail** - `UpdateOptionValue`, `UpdateStateValue`, `RetrieveAllOptionSets`,
  `RetrieveAllEntities`, `CreateAttribute`, `UpdateAttribute`, `DeleteAttribute` message executors.
- **FormattedValues from global OptionSets** (#218) - `Retrieve`/`RetrieveMultiple` resolve OptionSet
  labels from `OptionSetValuesMetadata` when entity-attribute metadata is absent.
- **Elastic tables** - `MarkAsElasticTable` / `IsElasticTable` (+ auto-detect from `EntityMetadata.TableType`),
  `partitionid`/`ttlinseconds` round-trip, opt-in `RemoveExpiredElasticRecords`, and validation that rejects
  multi-record transactions and Associate/Disassociate against elastic tables.
- **Plugin execution tracing** - `PluginExecutions`, `GetPluginStepTrace()`, `ClearPluginExecutions()`.
- **Plugin assertion helpers** - `AssertPluginExecuted<T>()`, `AssertPluginExecuted<T>(message)`,
  `AssertPluginExecutedTimes<T>(n)`, `AssertPluginNotExecuted<T>()`.
- **Relationship cascade behaviors** - metadata-driven Delete cascade (Cascade / RemoveLink / Restrict)
  for 1:N relationships, `AddCascadeDeleteRelationship` convenience helper, and Assign cascade. Self-
  referential/cyclic cascades terminate safely. (Share/Unshare/Reparent/Merge not yet simulated.)
- **Hierarchy cycle guard** - Create/Update reject circular parent/child references on self-referential
  (hierarchical) relationships, matching Dataverse ("...would create a loop in {entity} hierarchy.").
  Detected from self-referential 1:N `EntityMetadata` or via `AddSelfReferentialHierarchy(entity, attr)`;
  validated against a live Dataverse environment.
- **Full net10 test leg** - the shared test suite now runs against the `net10.0` build in CI (previously
  only 3 net10 smoke tests).

### Changed
- **Packaging**: emit a **symbol package** (`.snupkg`) with **Source Link** for step-into debugging;
  enabled Deterministic + ContinuousIntegrationBuild. Introduced **Central Package Management**
  (`Directory.Packages.props`). Unified the NuGet pack path onto `dotnet pack` and removed the redundant
  hand-maintained `DataverseFakes.nuspec`.
- Confirmed registered plugin steps **auto-fire** on Create/Update/Delete when
  `UsePipelineSimulation = true` (upstream #183), now verified end-to-end and assertable.

### Fixed
- **NU5048**: replaced the deprecated nuspec `<iconUrl>` with a packaged `<icon>`.
- Removed the unused `Newtonsoft.Json` dependency from the shipped library.

## [1.2.0] - 2026-06

### Added
- **Cross-platform targets** - the library now multi-targets `net462`, `net48`, and `net10.0`. The
  `net10.0` leg builds against `Microsoft.PowerPlatform.Dataverse.Client`.
- **XrmRealContext on net10** - ported to `ServiceClient` so live-connect compiles on all legs.

### Changed
- Upgraded FakeItEasy to 8.3.0.
- `net10.0` leg excludes .NET Framework-only workflow/CodeActivity simulation.

## [1.1.5] - 2026-04-07

### Changed
- Renamed project from FakeXrmEasy.Community to DataverseFakes.Community to respect the FakeXrmEasy trademark
- Namespace changed from `FakeXrmEasy` to `DataverseFakes`
- NuGet package ID changed from `FakeXrmEasy.Community` to `DataverseFakes.Community`

### Fixed
- FetchXml aggregate groupby now works correctly with OptionSet attributes
- Alias and name validation in aggregate FetchXml now checks actual values instead of string literals
- Test isolation issue with CounterPlugin static state across parallel test runs

## [1.1.4] - 2026-04-01

### Fixed
- Match Dataverse image column behavior in Retrieve vs RetrieveMultiple
- Resolve entityimage attribute not found in early-bound proxy validation

## [1.1.0] - 2026-01

### Added
- **ExecuteAsync Request Executor** - Full async operation support with AsyncOperation tracking
- **MetadataGenerator Public API** - `FromEarlyBoundEntity` and `CreateAttributeMetadataByType`
- **PicklistAttributeMetadata OptionSet Population** - Automatically populated from context
- **Composite Alternate Key Uniqueness** - Enforcement of uniqueness constraints
- **RowVersion / Optimistic Concurrency** - Full support for optimistic locking patterns
- **Alternate Keys in Associate/Disassociate** - Use alternate keys for relationship operations
- **Fiscal Period Operators** - `InFiscalPeriod`, `ThisFiscalPeriod`, `InFiscalYear`, `ThisFiscalYear`, and more
- **LIKE Wildcards Enhanced** - Character ranges `[A-Z]`, sets `[abc]`, negation `[^abc]`
- **CreateEntityRequest / UpdateEntityRequest / DeleteEntityRequest** - Entity metadata CRUD
- **Any/All Filter Operators** - Subquery-style filters via `JoinOperator.Any`, `NotAny`, `All`, `NotAll`

### Fixed
- ExecuteMultiple ContinueOnError and fault extraction
- Min Date Validation (01/01/1753)
- DateTime.Kind handling for DateOnly/TimeZoneIndependent fields
- Statecode Validation on Create

## [1.0.2] - 2025

### Added
- **Auto-Populate Entity Images** - No more manual pre/post image setup boilerplate
- **Automatic Relationship Discovery** - Initialize metadata once, relationships auto-register
- **Filtering Attributes Validation** - Pipeline simulation matches real Dataverse behavior
- **CreateMultiple / UpdateMultiple / DeleteMultiple / UpsertMultiple** - Transactional bulk operations

### Fixed
- FetchXML Multiple Filters - Multiple filter nodes now correctly combined with AND
- Left Outer Joins - Proper GroupJoin pattern for aggregate queries
- Between Dates - End dates include full day (23:59:59.999)
- Date Operators - ThisMonth, LastMonth, ThisWeek, LastWeek with timezone support
- EntityReference.Name - Automatically populated from PrimaryNameAttribute on retrieve

## [1.0.1] - 2025

### Added
- CalculateRollupFieldRequest support
- IPluginExecutionContext4 support

## [1.0.0] - 2025

### Added
- Initial release as a community-driven fork
- Focus exclusively on Dynamics 365 v9.x and later (Power Platform / Dataverse)
- Removed support for legacy CRM versions (2011-2016)
