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

> **Use it only in the tests that need it.** It adds locking work to every call, and a caller that is
> blocked really waits, so a suite that turns it on everywhere runs slower for no benefit.

What it does (the read, Upsert and duplicate-key behaviour was probed in a live organization on 2026-12-11):

| Behaviour | Detail |
|-----------|--------|
| One transaction per call | Each top-level service call is a transaction, together with the synchronous plugin steps it triggers and every service call those plugins make. `ExecuteMultiple` is the exception: each inner request commits on its own. |
| Row locks | A record that is created, updated (an empty update counts) or deleted is locked until the transaction ends. The lock covers that one record, never the table. Another transaction that writes the same record waits. |
| Reads | `Retrieve`, `RetrieveMultiple` (including linked tables and hierarchy conditions), addressing a record by alternate key, and the record lookups of `Upsert` and `Assign` never wait. They see every record as last committed: a record another transaction has changed shows its earlier values, one it is creating is not there, one it is deleting still is. A transaction sees its own changes. |
| No-lock reads | FetchXML `no-lock="true"` and `QueryExpression.NoLock` do not wait either, and return uncommitted data. |
| Constraint checks | Checks that enforce data rules behave like database constraints and wait for a record another transaction is writing when it affects the outcome: alternate-key and record-id uniqueness, reference validation (`ValidateReferences`), Restrict and cascade child lookup, and hierarchy loops. This includes references given by alternate key and the record checks of `Associate`. A write's final checks and the write itself happen as one step, so two transactions cannot both store the same key, and a record cannot be added under a parent another transaction is deleting. |
| Upsert | Its lookup is an ordinary read, so when another transaction is creating the same record (by id or alternate key), Upsert chooses create; the create waits for that transaction and then fails as a duplicate (`DuplicateRecordEntityKey`, 0x80060892, for an alternate key). |
| Rollback | If the call throws, everything the transaction created, updated or deleted is restored. This also gives `ExecuteTransaction` and the bulk messages a real rollback. |
| Asynchronous steps | Run after the transaction has committed and outside it, so each service call they make locks and releases at once. An exception they throw still reaches the caller, but the committed data stays. |
| Bulk messages | `CreateMultiple`, `UpdateMultiple` and `UpsertMultiple` run the pre-operation steps of every record, then write every record, then run the post-operation steps, so a pre-operation step does not see the other records of the same request. |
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
- **A concurrent duplicate record id** (two transactions creating, or upserting, the same new id) fails
  with the fake's existing `InvalidOperationException` ("There is already a record …"); Dataverse's error
  for this case has not been probed.
- **A plugin's Target on Create** is the stored record itself when the option is off (an existing
  behaviour); with the option on, post-operation and asynchronous steps get a copy.
- **Reference checks need `ValidateReferences`.** Without it a record can be added under a parent that a
  concurrent delete is removing, as it could be added under a parent that does not exist.
- **Lookup display names** (`EntityReference.Name` on retrieved records) and related records retrieved
  with `RelatedEntitiesQuery` are read as stored, so they can show another transaction's uncommitted data.
- **`UpsertMultiple` with the same new id twice** fails as a duplicate, because every record of the
  request is prepared before any is written. Without the option the second entry updates the first.
- **Bulk messages and N:N associations call the store directly.** With the option on, `CreateMultiple` /
  `UpdateMultiple` / `UpsertMultiple` and the intersect rows of `Associate` no longer go through
  `service.Create` / `service.Update`, so FakeItEasy call assertions or overrides on those methods do
  not see the individual records.
- **A plugin that calls the service from another thread** runs that call as a separate transaction. It
  waits on its own parent's locks and fails with a timeout.
- **Pre-validation steps** run inside the transaction (Dataverse runs them before it starts).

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

---

## Supported SDK Messages

DataverseFakes supports **70+ standard CRM messages**:

| Category | Messages |
|----------|----------|
| **CRUD** | Create, Retrieve, Update, Delete, Upsert, RetrieveMultiple |
| **Bulk** | CreateMultiple, UpdateMultiple, DeleteMultiple, UpsertMultiple, ExecuteMultiple, ExecuteTransaction, BulkDelete |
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
