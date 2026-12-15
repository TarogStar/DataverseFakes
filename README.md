# DataverseFakes

A modern, open-source unit testing framework for Dynamics 365 / Dataverse that mocks `IOrganizationService` with an in-memory context for fast plugin, workflow, and custom code testing.

[![NuGet](https://img.shields.io/nuget/v/DataverseFakes.Community.svg)](https://www.nuget.org/packages/DataverseFakes.Community)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

## Features

- **Unit test plugins** without deploying to a real environment
- **Test workflow activities** with in-memory execution (.NET Framework)
- **Fast execution** - run 1000+ tests in seconds
- **No server required** - test offline, no Dynamics 365 connection needed
- **Early and late bound** - works with generated entities or dynamic `Entity` objects
- **Cross-platform** - multi-targets `net462`, `net48`, and `net10.0`
- **70+ SDK messages** supported out of the box (including metadata & OptionSet CRUD)
- **Pipeline simulation** - register plugin steps that auto-fire on Create/Update/Delete, with filtering attributes, stages, and rank ordering
- **Plugin execution tracing** - assert which plugins ran with `AssertPluginExecuted<T>()`
- **Relationship cascades** - metadata-driven Cascade / RemoveLink / Restrict on delete
- **Elastic tables** - mark tables elastic, with partitionid/TTL and limitation validation
- **Assertion helpers** - fluent `AssertExists`, `AssertAttributeValue`, `AssertAssociated`, and more
- **FetchXML and QueryExpression** - full query translation with aggregates, joins, and date operators

---

## Getting Started

### Installation

```bash
dotnet add package DataverseFakes.Community
```

Or via Package Manager:
```bash
Install-Package DataverseFakes.Community
```

### Quick Example

```csharp
using DataverseFakes;
using Microsoft.Xrm.Sdk;
using Xunit;

public class AccountPluginTests
{
    [Fact]
    public void When_Account_Created_Should_Set_AccountNumber()
    {
        // Arrange
        var context = new XrmFakedContext();
        var target = new Entity("account")
        {
            ["name"] = "Contoso"
        };

        // Act
        context.ExecutePluginWithTarget<AccountNumberPlugin>(target);

        // Assert
        Assert.True(target.Contains("accountnumber"));
        Assert.NotNull(target["accountnumber"]);
    }
}
```

### Early-Bound Entities

```csharp
var context = new XrmFakedContext();
context.ProxyTypesAssembly = Assembly.GetExecutingAssembly();

var account = new Account
{
    Id = Guid.NewGuid(),
    Name = "Test Account"
};

context.Initialize(new List<Entity> { account });
var service = context.GetOrganizationService();
```

Late-bound tables can be used in the same context. A table without a proxy class is accepted when it is
known from `InitializeMetadata` or already holds records; a name known nowhere is rejected, as it would
be in Dataverse.

### Testing Workflow Activities

```csharp
var context = new XrmFakedContext();
var inputs = new Dictionary<string, object>
{
    { "Target", new EntityReference("account", Guid.NewGuid()) },
    { "InputText", "Hello" }
};

var outputs = context.ExecuteCodeActivity<MyCustomActivity>(inputs);
Assert.Equal("Hello World", outputs["OutputText"]);
```

---

## Plugin Pipeline Simulation

```csharp
var context = new XrmFakedContext();
context.UsePipelineSimulation = true;

// Register plugin steps with filtering attributes
context.RegisterPluginStep<AccountPlugin, Account>(
    message: "Create",
    stage: ProcessingStepStage.Preoperation,
    mode: ProcessingStepMode.Synchronous,
    rank: 1,
    filteringAttributes: new[] { "name", "revenue" }
);

// Entity images auto-populated from context
context.ExecutePluginWithTarget<MyPlugin>(target,
    messageName: "Update",
    stage: 40,
    preImageColumns: new ColumnSet(true),
    postImageColumns: new ColumnSet(true));
```

With `UsePipelineSimulation = true`, registered steps **auto-fire** on regular CRUD calls
(`service.Create` / `Update` / `Delete`) at the correct stage, honoring filtering attributes and rank:

```csharp
context.UsePipelineSimulation = true;
context.RegisterPluginStep<AccountPlugin>("Create", ProcessingStepStage.Postoperation);

service.Create(new Entity("account") { ["name"] = "Contoso" }); // AccountPlugin runs automatically
```

To register a step the way it is registered in Dataverse, with named images and configuration, use a
`PluginStepRegistration`:

```csharp
var step = new PluginStepRegistration("Update")
{
    PrimaryEntityLogicalName = "new_project",     // or PrimaryEntityTypeCode
    Stage = ProcessingStepStage.Preoperation,
    FilteringAttributes = new[] { "new_name" },
    UnsecureConfiguration = "<settings />",
    SecureConfiguration = "secret"
};
step.Images.Add(new PluginStepImage("PreImage", PluginStepImageType.PreImage, "new_name", "new_code"));

context.RegisterPluginStep<NamingPlugin>(step);
```

- **Images:** the plugin receives exactly the registered images, under their names and limited to their
  attributes (none listed means every attribute). Steps registered without images keep the default
  `PreImage` / `PostImage` with every attribute. As in Dataverse, a pre-image on Create, a post-image on
  Delete, and a post-image on a stage other than post-operation are rejected at registration.
- **Configuration:** the plugin is created for each execution through the constructor Dataverse uses:
  `(string unsecureConfiguration, string secureConfiguration)`, else `(string unsecureConfiguration)`. The
  unsecure configuration is also stored on the step record. Configuration for a plugin with neither
  constructor is rejected. To build the plugin yourself, pass a factory:
  `context.RegisterPluginStep(step, () => new NamingPlugin(...))`.
- **Late-bound tables:** a step registered by `PrimaryEntityLogicalName` is matched by the table's
  `ObjectTypeCode` from its `EntityMetadata` when that is known, otherwise by its logical name.

The pipeline gives steps the `ParentContext`, `Depth` and images a live Dataverse org gives them (verified against a live org, December 2026).

- **ParentContext:** a Create, Update or Delete step's parent is its operation at stage 30. Above that come
  the messages that started it: `Upsert`, `ExecuteTransaction`, a calling plugin's step, and so on. Each
  record of a `CreateMultiple` / `UpdateMultiple` / `UpsertMultiple` hangs under the bulk message at the
  step's stage. The Update that `SetState` or `Assign` makes hangs directly under that message. A
  pre-validation (stage-10) step runs before its operation's stage-30 level exists: its parent is the
  operation's caller (none for a client's request, the bulk message at stage 10 for a bulk record, the calling
  step for a plugin's call), and its inputs are the request's own (`FromSandbox` when a plugin sent it,
  `ConcurrencyBehavior` for an Update or Delete). What an asynchronous plugin sends has no ParentContext, and
  what a pre-validation step inside a transaction sends hangs under that step's parent (e.g. the
  `ExecuteTransaction` level). An `Upsert` a synchronous plugin sends adds no `Upsert` level.
- **Depth:** what a plugin does through the service runs one level deeper, including a plugin you run
  yourself with `ExecutePluginWith`, except an `Upsert` (its Create or Update runs at the plugin's depth). So
  do the records of a deep insert and the child Update of a 1:N Associate or Disassociate, and the records a
  message such as `QualifyLead` writes: they run at Depth 2 under the platform message's stage-30 level
  (`QualifyLead`, `Close` for `CloseIncident`, `Win` for `WinOpportunity`), itself at Depth 2; a state change it
  makes runs at Depth 3 under a copy of that level. A chain deeper than 12 fails with `SdkCorrelationTokenDepthTooHigh` (0x80044182), the "infinite
  loop" fault.
- **IsInTransaction:** a pre-validation step reports whether its operation runs in a transaction: false for a
  client's request, an `ExecuteMultiple` item, a bulk request's records and what an asynchronous or top-level
  pre-validation step sends; true for what a synchronous stage-20 or stage-40 step sends, inside an
  `ExecuteTransaction` and for the records `QualifyLead` writes. Stage-20 and synchronous stage-40 steps report
  true.
- **Create / CreateMultiple, Update / UpdateMultiple and Delete / DeleteMultiple share one pipeline:** a step on
  either message runs for both, by rank (the lower first). At equal rank Dataverse does not guarantee which runs
  first; the fake runs the request's own message first, but don't depend on it. A step on a bulk message gets the records in
  `Targets` and their images in `IPluginExecutionContext4.PreEntityImagesCollection` /
  `PostEntityImagesCollection`. A change it makes to a record is the change the record's own steps see.
  A mixed `UpsertMultiple` runs its creates and updates stage by stage together (all pre-validation, all
  pre-operation, then the writes, then all post-operation). On a standard table a bulk request is
  all-or-nothing, also without transaction simulation (with concurrent callers, isolation needs
  `UseTransactionSimulation`; see [Transactions](#transactions-and-row-locks)): when a record cannot be written (e.g. two records would get the same alternate
  key) or a synchronous step fails, everything the request wrote is put back, its steps' writes and
  deep-insert records included (asynchronous steps, even those of records its steps wrote, run only once it
  has succeeded and undo nothing; only the writes of top-level pre-validation steps, which stay, have theirs
  run either way) and the request fails with the fault a single Create / Update
  gives; a failed bulk request keeps the inner fault's `ErrorCode`. A duplicate alternate-key value is the
  exception: the bulk request fails with the SQL unique-index error, unwrapped (see
  [Alternate Keys](#alternate-keys)); so is a `CreateMultiple` naming one id twice or an id that already exists, which fails with
  `DuplicateRecord` (0x80040237), "Cannot insert duplicate key." after every record's pre-validation and
  pre-operation steps. An `UpdateMultiple` naming a record twice
  does not fail: the Update steps run for both targets and both are written. Dataverse documents no order for
  repeated targets; every live probe so far fits "the later target is written first, the earlier last" (the
  earlier target's value for a shared column, plus a column only the later one sets), and the fake writes them
  that way. That is what a live org did, not a guarantee: don't depend on it. An `UpsertMultiple` naming an existing record twice updates it
  once, with the first target's values, and each position gets its result (probed live). On an elastic table a bulk request is
  not transactional (see [Elastic Tables](#elastic-tables)).
- **Asynchronous steps:** their chain is rebuilt as Dataverse does: every level takes the step's message,
  asynchronous mode, depth and record id (e.g. a bulk record's step sees `Create/40 <- Create/30`), also
  for `Assign`, `SetStateDynamicEntity`, `Associate` and `Disassociate` steps. The levels drop `Targets`,
  except for a step on the bulk message of an actual bulk request: an asynchronous `UpdateMultiple` step's
  parent keeps it (likewise for `CreateMultiple`, and the levels under an `UpsertMultiple`). They run after all the
  synchronous steps, the request message's first (a `CreateMultiple`'s before its records' Create steps).
  With or without transaction simulation they run once the request has finished (an Update's asynchronous
  SetStateDynamicEntity steps after its synchronous post-operation steps), outside any undo, and not at all
  when it fails, except those of writes that stay anyway (what a top-level pre-validation step writes, and the
  side writes of an elastic bulk request that partly failed), which run before its fault reaches the caller.
  They never undo or pre-empt the request's writes; an exception one throws reaches the caller after the data
  is committed.
  One failing asynchronous step does not stop the others.
- **ConcurrencyBehavior:** an SDK Update carries it (the request's value, `Default` when it sets none) on
  its steps and stage-30 level, a Delete on its level and stage-10 steps, and an `UpdateMultiple` on its levels and bulk steps. Writes the platform makes itself (bulk
  records, Assign, SetState, deep insert) do not carry it.
- **Other messages:** steps on `SetStateDynamicEntity` (which `SetState` runs; steps on `SetState` do not),
  `Assign`, `Associate` and `Disassociate` run. Their ParentContext is that of the request itself (none at
  the top level, the calling step when a plugin sent it). An Update that sends `statecode` also runs the
  `SetStateDynamicEntity` steps, with the Update's images; the `State` / `Status` their pre-steps set is
  what the Update stores. Queue items run their Create / Delete steps under `AddToQueue` /
  `RemoveFromQueue`. A single Delete also runs the `DeleteMultiple` steps (input `Targets` with the one record;
  stage 10 with `ConcurrencyBehavior` and no parent; stages 20 and 40 under the Delete's stage-30 level, or with
  no parent and `ConcurrencyBehavior` on an elastic table); a cascade runs no stage-10 step of the records it deletes, only their
  stage-20 and stage-40 steps, under the parent's Delete at stage 30. Assign and `SetStateDynamicEntity` steps get their registered images and share
  `SharedVariables`; the owner or status a pre-step puts in their inputs is what is stored. Assigning a
  record to its current owner runs no Update and does not cascade to its children. Associate and
  Disassociate steps have primary entity `none`; a 1:N one updates the child (referencing) record whether
  the request names it as target or related record. Intersect rows and team memberships run no Create /
  Delete steps. A pre-image on a `CreateMultiple` step is rejected at registration.
- **A failing step:** when a synchronous step throws, the service call faults as in Dataverse (verified
  against a live Dataverse org):
  - An `InvalidPluginExecutionException` gives a `FaultException<OrganizationServiceFault>` with `ErrorCode`
    0x80040265 (`IsvAborted`) and its message unchanged (bulk requests too). `ErrorDetails` holds
    `OperationStatus`, `SubErrorCode` (the exception's own code if it set one, else -2146233088) and the
    `Plugin.*` keys; `Plugin.PluginTrace` is what that step itself traced (not another thread's step, nor a
    step nested in it).
  - Any other exception the plugin throws gives 0x80040224 with its message and no error details.
  - An exception the fake itself raises inside a plugin's service call passes through unchanged.
  - `WrapPluginExceptionsInFaults = false` lets the plugin's own exception reach the caller unchanged on every path.
  - `ExecutePluginWith*` always throws the plugin's own exception.

---

## Transactions and Row Locks

Off by default. `UseTransactionSimulation` makes service calls behave as database transactions, so a
test can call the service from several threads and see the blocking, ordering and rollback Dataverse
would produce.

```csharp
var context = new XrmFakedContext
{
    UsePipelineSimulation = true,
    UseTransactionSimulation = true,
    LockTimeout = TimeSpan.FromSeconds(5)   // default 30 s
};
context.RegisterPluginStep<NumberingPlugin>("Create", ProcessingStepStage.Preoperation);
var service = context.GetOrganizationService();

Parallel.For(0, 8, i => service.Create(new Entity("new_child") { ["new_parentid"] = parentRef }));
```

Concurrent callers need it for isolation: without it the fake does not isolate them, so two
`IfRowVersionMatches` writes can both pass the version check, and a failed bulk request's undo can
overwrite another caller's write to the same row.

> **Use it only in the tests that need it.** It adds locking work to every call, and a caller that is
> blocked really waits, so a suite that turns it on everywhere runs slower for no benefit.

What it does (the read, Upsert and duplicate-key behaviour was probed in a live organization on 2026-12-11):

| Behaviour | Detail |
|-----------|--------|
| One transaction per call | Each top-level service call is a transaction, together with the synchronous plugin steps it triggers and every service call those plugins make. `ExecuteMultiple` is the exception: each inner request commits on its own. |
| Row locks | A record that is created, updated (an empty update counts) or deleted is locked until the transaction ends. The lock covers that one record, never the table. Another transaction that writes the same record waits. |
| Reads | `Retrieve`, `RetrieveMultiple` (including linked tables and hierarchy conditions), addressing a record by alternate key, and the record lookups of `Upsert` and `Assign` never wait. They see every record as last committed: a record another transaction has changed shows its earlier values, one it is creating is not there, one it is deleting still is. A transaction sees its own changes. |
| Shares | `GrantAccess`, `ModifyAccess` and `RevokeAccess` lock the principal's share of the record. `RetrievePrincipalAccess` and `RetrieveSharedPrincipalsAndAccess` from another caller see the committed shares until the transaction commits (and never see them if it rolls back); the writer sees its own. |
| No-lock reads | FetchXML `no-lock="true"` and `QueryExpression.NoLock` do not wait either, and return uncommitted data. |
| Constraint checks | Checks that enforce data rules behave like database constraints and wait for a record another transaction is writing when it affects the outcome: alternate-key and record-id uniqueness, reference validation (`ValidateReferences`), Restrict and cascade child lookup, and hierarchy loops. This includes references given by alternate key and the record checks of `Associate`. A write's final checks and the write itself happen as one step, so two transactions cannot both store the same key, and a record cannot be added under a parent another transaction is deleting. |
| Upsert | Its lookup is an ordinary read, so when another transaction is creating the same record (by id or alternate key), Upsert chooses create; the create waits for that transaction and then fails as a duplicate (`DuplicateRecordEntityKey`, 0x80060892, for an alternate key). |
| Rollback | If the call throws, everything the transaction created, updated or deleted is restored, and so are access rights it granted, modified or revoked. This also gives `ExecuteTransaction` and the bulk messages a real rollback. A service call that fails inside the transaction dooms it even when a plugin catches the failure: the whole call is rolled back and faults with 0x8009000C ("ISV code reduced the open transaction count. ...", `ErrorCodes.IsvCodeReducedOpenTransactionCount`). A caught failed read does not (`service.Retrieve` of a missing id, as in a live org, or a read-only message such as `RetrieveRequest` or `FetchXmlToQueryExpression` sent through `Execute`), nor a request the fake does not implement (`PullRequestException`). |
| Duplicate record id | Two transactions creating, or upserting, the same new id: the later one waits, then fails with `DuplicateRecord` (0x80040237), "Cannot insert duplicate key.", as a Create with an existing id does (verified against a live Dataverse org). |
| Pre-validation | Stage-10 steps of a top-level operation run before its transaction starts, as verified against a live Dataverse org: what they write stays if the operation then fails (or the step throws after writing), and a failed write they catch does not doom it. An operation is top-level when no transaction is open on its call path: a client's request, each record of a top-level bulk request, an `ExecuteMultiple` item, and what an asynchronous plugin or a top-level stage-10 step sends. A Create, Update or Delete locks its row only after them, so they can write the record without waiting for it. The asynchronous steps of what they write run once the call has finished, whether it succeeds or fails. Stage-10 steps of an operation a synchronous stage-20 or stage-40 step starts, of an `ExecuteTransaction`'s requests and of the records `QualifyLead` writes run inside the transaction (verified live); the fake treats the records other such messages write the same way (the resolution and SetState of `CloseIncident`, the writes of a custom executor). The same applies to a bulk request's all-or-nothing undo without the option. |
| Asynchronous steps | Run once the call's synchronous work has finished, after the transaction has committed and outside it, so each service call they make locks and releases at once. None run if the call fails, except those of writes that stay anyway (see Pre-validation). They never undo or pre-empt the call's writes: an exception one throws reaches the caller after the data is committed. |
| Bulk messages | `CreateMultiple`, `UpdateMultiple` and `UpsertMultiple` run the pre-operation steps of every record, then write every record, then run the post-operation steps, so a pre-operation step does not see the other records of the same request. On an elastic table they run without a transaction and a record that cannot be written leaves the others written (see [Elastic Tables](#elastic-tables)). |
| Timeout | A lock wait longer than `LockTimeout` throws a `FaultException<OrganizationServiceFault>` ("Lock wait timed out ..."). |
| Deadlock | Two transactions waiting on each other's records: one fails at once with a deadlock fault and is rolled back, the other continues. |
| Direct plugin runs | `ExecutePluginWith*` for a pre-operation or synchronous post-operation step is one transaction too. |

Not covered:

- **Direct access to `context.Data`** bypasses locks, committed reads and rollback, as do `Initialize`
  and `context.CreateQuery`. Use them to seed and to assert, not as the code under test. (`Initialize`
  called from inside a running transaction, such as from a plugin, does take part in it.)
- **Messages that edit stored records without going through Create, Update or Delete** are not locked
  or rolled back.
- **Reads are serialized with lock changes.** A read holds the lock table while it runs, so it sees one
  consistent picture; meanwhile other callers wait to take or release locks. Concurrent queries
  therefore run one at a time.
- **Reference checks wait** for a referenced record another transaction is writing. This is how a
  database foreign key behaves; it has not been probed against Dataverse.
- **A plugin's Target on Create** is the stored record itself when the option is off (an existing
  behaviour); with the option on, post-operation and asynchronous steps get a copy.
- **Reference checks need `ValidateReferences`.** Without it a record can be added under a parent that a
  concurrent delete is removing, as it could be added under a parent that does not exist.
- **Lookup display names** (`EntityReference.Name` on retrieved records) and related records retrieved
  with `RelatedEntitiesQuery` are read as stored, so they can show another transaction's uncommitted data.
- **`UpsertMultiple` with the same new id twice** fails as a duplicate, because every record of the
  request is prepared before any is written (with or without the option).
- **Bulk messages and N:N associations call the store directly.** With or without the option,
  `CreateMultiple` / `UpdateMultiple` / `UpsertMultiple` and the intersect rows of `Associate` no longer go through
  `service.Create` / `service.Update`, so FakeItEasy call assertions or overrides on those methods do
  not see the individual records.
- **A plugin that calls the service from another thread** runs that call as a separate transaction. It
  waits on its own parent's locks and fails with a timeout.

---

## Plugin Execution Tracing & Assertions

Every plugin execution (explicit or pipeline-fired) is recorded, so you can assert what ran:

```csharp
context.AssertPluginExecuted<AccountPlugin>();              // ran at least once
context.AssertPluginExecuted<AccountPlugin>("Create");      // ran for the Create message
context.AssertPluginExecutedTimes<AccountPlugin>(1);        // ran exactly once
context.AssertPluginNotExecuted<ValidationPlugin>();        // never ran

foreach (var rec in context.PluginExecutions)              // structured execution log
    Console.WriteLine($"{rec.Stage} {rec.MessageName} {rec.PluginType.Name}");

Console.WriteLine(context.GetPluginStepTrace());           // human-readable dump
context.ClearPluginExecutions();
```

---

## Assertion Helpers

Fluent, test-runner-neutral assertions over the in-memory data:

```csharp
context.AssertExists("account", accountId);
context.AssertDoesNotExist("account", accountId);
context.AssertAttributeValue("account", accountId, "name", "Contoso");
context.AssertHasAttribute("account", accountId, "name");
context.AssertAttributeNull("account", accountId, "fax");
context.AssertAssociated("account", accountId, "contact", contactId, "account_contacts");
context.AssertRecordCount("account", 3);
```

---

## Relationship Cascades

Simulate Dataverse cascade behavior on delete. Register from metadata, or with the convenience helper:

```csharp
context.AddCascadeDeleteRelationship(
    schemaName: "account_contacts",
    referencedEntity: "account",      // parent
    referencingEntity: "contact",     // child
    referencingAttribute: "parentcustomerid",
    deleteBehavior: CascadeType.Cascade);   // or RemoveLink / Restrict

service.Delete("account", accountId);  // child contacts are cascade-deleted
```

`CascadeConfiguration` on initialized `EntityMetadata` is auto-applied. Restrict throws and leaves data
unchanged when children exist; RemoveLink nulls the child lookup. (Share/Reparent are not yet simulated.)

Self-referential hierarchies reject circular references on Create/Update, matching Dataverse:

```csharp
context.AddSelfReferentialHierarchy("account", "parentaccountid");
// service.Update setting A.parentaccountid = B when B.parentaccountid = A throws:
//   "Creating this parental association would create a loop in account hierarchy."
```

Hierarchies are also auto-detected from self-referential 1:N `EntityMetadata`. The guard catches both
direct self-references and transitive loops, and is inert unless a hierarchy is registered.

---

## Elastic Tables

```csharp
context.MarkAsElasticTable("contoso_telemetry");
context.IsElasticTable("contoso_telemetry"); // true (also auto-detected from EntityMetadata.TableType)

// partitionid + ttlinseconds round-trip; bulk messages work; opt-in TTL purge:
var removed = context.RemoveExpiredElasticRecords("contoso_telemetry", DateTime.UtcNow);
```

Elastic limitations are enforced: multi-record transactions (`ExecuteTransaction`) and
`Associate`/`Disassociate` against an elastic table throw, matching Dataverse.

Bulk messages on an elastic table behave as probed live,
with or without `UseTransactionSimulation`:

- There are no stage-30 levels: a single Create/Update step has no ParentContext, a bulk record's step has
  only the bulk message at its stage, and a step on the bulk message has none.
- Every record's pre-validation and pre-operation steps run before any write; a step or validation failure
  fails the whole request (nothing stored).
- A record that cannot be written does not stop the others: `CreateMultiple` with an existing id faults with
  0x80048D08 (`ErrorCodes.IsvAbortedConflict`), "CreateMultiple failed to Create all entities (409).", and
  `DeleteMultiple` with a missing id with 0x80048D02 (`ErrorCodes.IsvAbortedNotFound`), "DeleteMultiple failed
  to Delete all entities (404).". The other records stay written, no post-operation step runs, and
  `ErrorDetails["Plugin.BulkApiErrorDetails"]` lists every record in request order:
  `[{"RequestIndex":0,"Id":"...","StatusCode":200},{"RequestIndex":1,"Id":"...","StatusCode":409},...]`.
- `UpdateMultiple` naming a missing record updates nothing and faults with 0x80048D02, "The HTTP status code
  of the response was not expected (404)." (the following "Item with Id ..." line is approximate), without
  `BulkApiErrorDetails`. A record deleted after the request's pre-operation steps and before it is written is
  not found either (status 404 in the bulk fault), rather than written to a row no longer stored.
- The writes of a bulk request take each record's row lock only as the record is written (with transaction
  simulation): a `DeleteMultiple` waits for a record another transaction is writing. When a record cannot be
  written, what the pre-operation steps wrote stays, and its asynchronous steps run.
- `UpsertMultiple` runs no Create, CreateMultiple, Update or UpdateMultiple steps and does not validate the
  columns (a text longer than its `MaxLength` is stored).
- `UpdateMultiple` naming a record twice writes the first target only and faults with 0x80048D09
  (`ErrorCodes.IsvAbortedPreconditionFailed`), "UpdateMultiple failed to Update all entities (412).", the
  repeat listed with status 412; no post-operation step runs.
- `UpdateMultiple` with a text longer than its column's `MaxLength` fails as a whole with 0x80044331
  (`ErrorCodes.StringLengthTooLong`), "A validation error occurred.  The length of the '{column}' attribute of
  the '{table}' entity exceeded the maximum allowed length of '{n}'."; nothing is updated. A standard table
  gives the same fault (single Create, CreateMultiple, single Update).
- A number outside its column's `MinValue` / `MaxValue` fails the whole request (single or bulk), on standard
  tables too. A whole number faults with 0x8004432F (`ErrorCodes.IntegerValueOutOfRange`), "A validation error
  occurred. The value {value} of '{column}' on record of type '{table}' is outside the valid range. Minimum
  Value: {min}, Maximum value: {max}"; a decimal, float or currency value with 0x80044330
  (`ErrorCodes.DecimalValueOutOfRange`), "A validation error occurred for {table}.{column}. The value {value} of
  type {type} is outside the valid range({min} to {max})." Big integer columns are not range checked.
- A lookup to a record that does not exist is accepted on Create and Update (no reference check, even with
  `ValidateReferences`).
- `DeleteMultiple` runs its own stage-10 steps (input `Targets`), then every record's pre-validation Delete steps
  (a missing id's too), its own stage-20 steps, every record's pre-operation Delete steps (each under
  `DeleteMultiple` at the step's stage, no stage-30 level), then deletes and runs its own stage-40 steps (no
  parent); when an id is missing, no post-operation step runs. The first target's table decides:
  its steps run for every target, and a target of a standard table counts as not found (404). A step failing faults with the step's own fault (0x80040265),
  deletes nothing, and the steps of later records do not run. A single Delete's steps
  have no ParentContext and carry `ConcurrencyBehavior`.

- With `ConcurrencyBehavior.IfRowVersionMatches` (a request parameter on `UpdateMultiple`), a target whose
  `RowVersion` is stale fails with 412 like a repeated target: the other records are updated, no
  post-operation step runs, and the fault is 0x80048D09, "UpdateMultiple failed to Update all entities (412).".
  A target without a `RowVersion` is not checked and is updated.
  A single `Update` with a stale `RowVersion` updates nothing and faults with 0x80048D09 (not the standard
  table's 0x80060882) and the storage's full response text, as live: "The HTTP status code of the response was not
  expected (412).", a blank line, "Status: 412", "Response: " and the JSON body ("An optimistic concurrency error
  was encountered for item with id:'{id}'. Retry with the latest version of the resource." with its Cosmos DB
  details). Only the `Plugin.PluginTrace` detail is approximate.
  A single `Update` without a `RowVersion` succeeds (no 0x80060883). A single `Delete` with `IfRowVersionMatches`
  faults with the same 412 fault for a stale `RowVersion` and for a missing one. A single `Update` or `Delete`
  runs its pre-validation and pre-operation steps before the check, and a Create with an id that already exists
  runs them before it faults with 0x80048D08 and the storage's 409 text in the same form ("Failed to create as an
  item with {id} already exists."); nothing is written. On a standard table, by contrast, an
  `UpdateMultiple` with a stale target or one without a `RowVersion` fails as a whole (0x80060882 / 0x80060883)
  and updates nothing, like a single `Update`. On a standard table an `IfRowVersionMatches` Update,
  UpdateMultiple or Delete checks the RowVersion after the (per-record) pre-validation steps and before any
  pre-operation step (and, for a Delete, before the cascades), as verified against a live Dataverse org.
  A `DeleteMultiple` carrying the `ConcurrencyBehavior` parameter is rejected before any step with 0x80040315
  (`ErrorCodes.NotSupported`), "Unrecognized request parameter: ConcurrencyBehavior", and deletes nothing, as
  verified against a live Dataverse org. The fake rejects it whatever its value, on any table.
- `DeleteMultiple` exists for elastic tables only, as in Dataverse: on a standard table it fails with 0x8004023B
  (`ErrorCodes.InvalidOperation`), "DeleteMultiple has not yet been implemented", after its stage-10 steps
  (DeleteMultiple's, then each target's Delete), and deletes nothing (verified against a live Dataverse org). The
  first target's table decides. Delete standard
  records one by one, through `ExecuteMultiple`, or with `BulkDelete`.
- `RowVersion` on an elastic record is an ETag-style string live (e.g. `ff025196-0000-0200-0000-6b20687b0000`);
  the fake keeps the version number it uses for standard tables. Pass back the `RowVersion` you retrieved and
  the comparison works either way; don't parse it. With `UseTransactionSimulation`, a record's RowVersion
  check and write are one step against other writers: two concurrent calls with the same RowVersion cannot
  both write it.

The write failures verified live are a duplicate id (409), a missing id (404), a repeated `UpdateMultiple`
target or a stale `RowVersion` (412), a column validation failure and a failing step (both fail the whole
request); a lookup to a missing record is accepted. Other write failures were not observed (the fake reports
them as status 400 / `IsvAborted`).

---

## Supported SDK Messages

DataverseFakes supports **70+ standard CRM messages**:

| Category | Messages |
|----------|----------|
| **CRUD** | Create, Retrieve, Update, Delete, Upsert, RetrieveMultiple |
| **Bulk** | CreateMultiple, UpdateMultiple, DeleteMultiple (elastic tables only, as in Dataverse), UpsertMultiple, ExecuteMultiple, ExecuteTransaction, BulkDelete |
| **Async** | ExecuteAsync (with AsyncOperation tracking) |
| **Relationships** | Associate, Disassociate, Assign (with alternate key support) |
| **Security** | GrantAccess, RevokeAccess, ModifyAccess, RetrievePrincipalAccess, AddUserToRecordTeam |
| **Teams** | AddMembersTeam, RemoveMembersTeam |
| **Queues** | AddToQueue, PickFromQueue, RemoveFromQueue |
| **Sales** | QualifyLead, WinOpportunity, LoseOpportunity, CloseQuote, WinQuote, ReviseQuote, CloseIncident |
| **Entity Metadata** | CreateEntity, UpdateEntity, DeleteEntity, RetrieveEntity, RetrieveAllEntities, RetrieveAttribute, CreateAttribute, UpdateAttribute, DeleteAttribute, RetrieveRelationship, RetrieveMetadataChanges |
| **OptionSet Metadata** | CreateOptionSet, UpdateOptionSet, DeleteOptionSet, RetrieveOptionSet, RetrieveAllOptionSets, InsertOptionValue, UpdateOptionValue, InsertStatusValue, UpdateStateValue |
| **Utility** | WhoAmI, RetrieveCurrentOrganization (endpoints only, url from `context.OrganizationUrl`), RetrieveVersion, CalculateRollupField, InitializeFrom, FetchXmlToQueryExpression, SendEmail, PublishXml |

---

## Query Support

### Result Ordering

DataverseFakes matches Dataverse behavior: **result ordering is not guaranteed unless you explicitly specify an `OrderExpression` or `<order />` clause.** Use set/membership assertions instead of index-based assertions:

```csharp
var results = service.RetrieveMultiple(query);
var ids = results.Entities.Select(e => e.Id).ToList();
Assert.Contains(expectedId, ids);
```

### Condition Operators

| Category | Operators |
|----------|-----------|
| **Comparison** | Equal, NotEqual, GreaterThan, GreaterEqual, LessThan, LessEqual |
| **Null** | Null, NotNull |
| **String** | Like (with `%`, `_`, `[A-Z]`, `[abc]`, `[^abc]`), NotLike, BeginsWith, EndsWith, Contains |
| **Set** | In, NotIn, Between, NotBetween, ContainValues, DoesNotContainValues |
| **User/Business** | EqualUserId, NotEqualUserId, EqualBusinessId, NotEqualBusinessId |
| **Date** | Today, Yesterday, Tomorrow, Last7Days, LastXDays, NextXDays, ThisWeek, ThisMonth, ThisYear, and many more |
| **Fiscal** | InFiscalYear, InFiscalPeriod, ThisFiscalPeriod, LastFiscalPeriod, NextFiscalPeriod |
| **Any/All** | JoinOperator.Any, NotAny, All, NotAll (subquery-style filters) |

On a multi-select choice column, `ne` and `not-in` include rows without a value, and `not-contain-values` returns
every row (including rows that contain the value), as verified against a live Dataverse org.

### Entity Name Columns

A condition (`eq`, `ne`, `in`, `not-in`) on `sdkmessagefilter.primaryobjecttypecode` /
`secondaryobjecttypecode`, or on any column whose metadata type is `EntityName`, accepts either the
table's logical name or its object type code, as Dataverse does. The code is resolved through the
`ObjectTypeCode` of the initialized `EntityMetadata`. The column is returned as it was stored.

### FetchXML Aggregates

```csharp
var fetchXml = @"<fetch aggregate='true'>
  <entity name='contact'>
    <attribute name='contactid' alias='count' aggregate='count' />
    <attribute name='lastname' alias='group' groupby='true' />
  </entity>
</fetch>";

var results = service.RetrieveMultiple(new FetchExpression(fetchXml));
```

---

## Alternate Keys

```csharp
// Define alternate keys
context.AddAlternateKey("account", "accountnumber", "Account Number Key");
context.AddAlternateKey("product", new[] { "productnumber", "productcategoryid" }, "Composite Key");

// Retrieve by alternate key
var entity = new Entity("account");
entity.KeyAttributes["accountnumber"] = "ACC-001";
var result = service.Retrieve("account", entity.KeyAttributes, new ColumnSet(true));

// Upsert by alternate key
var upsert = new Entity("account");
upsert.KeyAttributes["accountnumber"] = "ACC-002";
upsert["name"] = "New or Updated";
service.Execute(new UpsertRequest { Target = upsert });
```

Duplicate key values fail as in Dataverse (probed live):

- **Single Create / Update:** `DuplicateRecordEntityKey` (0x80060892), "Entity Key {table} {key} violated. A record
  with the same value for {columns} already exists. A duplicate record cannot be created. Select one or more unique
  values and try again." Names are display names from the metadata, falling back to schema then logical names (a
  key with neither is named by its columns). A Create's pre-validation and pre-operation steps run before the
  fault (verified against a live Dataverse org).
- **CreateMultiple / UpdateMultiple / UpsertMultiple** (against an existing record or within the request):
  `CrmSQLUniqueIndexOrConstraintViolation` (0x80073002), " Sql error: The operation attempted to insert a duplicate
  value for an attribute with a unique constraint. CRM ErrorCode: -2147012606 Sql ErrorCode: -2146232060 Sql Number:
  2601", and nothing from the request is stored. This includes an `UpsertMultiple` naming the same new key twice.
  Against an existing record, every record's pre-validation and pre-operation steps run first, the duplicate's
  too (probed live).
- Several key columns are named joined with ", " (probed live: "... the same value for Key A, Key B ...").

---

## Known Limitations

| Limitation | Description |
|------------|-------------|
| Complex Aggregations | Some complex FetchXML aggregations may not match Dataverse behavior exactly |
| Calculated Fields | Require manual setup via `CalculateRollupFieldRequest` |
| Business Rules | Client-side business rules are not simulated |
| Transactions | Service calls are not transactional and take no row locks unless `UseTransactionSimulation` is on; see [Transactions and Row Locks](#transactions-and-row-locks) for what that covers |
| Real-time Workflows | Workflows and flows are not automatically triggered |
| File/Image Attributes | Limited support for file and image column types |
| OOB cascade rules | Out-of-box cascade behaviors are not built in — register them with `AddCascadeDeleteRelationship(...)` or supply `CascadeConfiguration` via `InitializeMetadata` |
| Labels without metadata | `FormattedValues` use configured labels only when attribute metadata is loaded; without it, option sets fall back to the numeric value and booleans to "Yes"/"No" (Dataverse's default two-option labels, which differ from customized labels like "Allow") |

---

## Building from Source

```bash
build.bat              # Restore, build, and test
build.bat test         # Run tests only
build.bat pack         # Create NuGet package (+ symbol package)
```

**Target Platforms**: Dynamics 365 v9.x and later. The library multi-targets **`net462`**, **`net48`**,
and **`net10.0`**. The .NET Framework legs build against the `Microsoft.CrmSdk.*` assemblies; the `net10.0`
leg builds against `Microsoft.PowerPlatform.Dataverse.Client` (same `Microsoft.Xrm.Sdk` identity as modern
consumers). Workflow/CodeActivity simulation (`ExecuteCodeActivity`) is .NET Framework only; `XrmRealContext`
(live-connect) works on all legs (via `ServiceClient` on `net10.0`).

The package ships **Source Link** and a **symbol package (`.snupkg`)** so you can step into the framework
while debugging.

---

## Contributing

1. Fork the repository
2. Create a feature branch
3. Write tests for your changes
4. Open a Pull Request

All new features and bug fixes must include unit tests.

---

## License

MIT License - see [LICENSE.md](LICENSE.md) for details.

## Attribution

This project is derived from [FakeXrmEasy](https://github.com/jordimontana82/fake-xrm-easy), originally created by Jordi Montana and contributors.

**FakeXrmEasy is a registered trademark of Jordi Montana.** This project is not affiliated with or endorsed by the trademark holder.

See [CHANGELOG.md](CHANGELOG.md) for version history.
