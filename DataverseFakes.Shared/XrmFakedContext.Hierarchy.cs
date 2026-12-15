using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;

namespace DataverseFakes
{
    /// <summary>Self-referential hierarchies: cycle checks on Create and Update, as Dataverse rejects them.</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Registry of self-referential hierarchical lookups: maps entity logical name to the
        /// set of referencing attribute names that represent the parent pointer in a hierarchy.
        /// Populated via <see cref="AddSelfReferentialHierarchy"/>, from initialized
        /// <see cref="OneToManyRelationshipMetadata"/> where ReferencedEntity == ReferencingEntity,
        /// and from any <see cref="CascadeRule"/> where ReferencedEntity == ReferencingEntity.
        /// </summary>
        private readonly Dictionary<string, HashSet<string>> _hierarchyLookups =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Registers a self-referential hierarchical lookup so that Create/Update operations on
        /// the entity are checked for parent/child cycles.  Call this when full EntityMetadata
        /// is not available (e.g. in simple unit tests that use late-bound entities).
        /// </summary>
        /// <param name="entityLogicalName">The logical name of the hierarchical entity (e.g. "account").</param>
        /// <param name="referencingAttribute">The lookup attribute that points to the parent record
        /// of the same entity type (e.g. "parentaccountid").</param>
        public void AddSelfReferentialHierarchy(string entityLogicalName, string referencingAttribute)
        {
            if (string.IsNullOrWhiteSpace(entityLogicalName) || string.IsNullOrWhiteSpace(referencingAttribute))
            {
                return;
            }

            if (!_hierarchyLookups.TryGetValue(entityLogicalName, out var attrs))
            {
                attrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _hierarchyLookups[entityLogicalName] = attrs;
            }
            attrs.Add(referencingAttribute);
        }

        /// <summary>
        /// Registers a hierarchy lookup discovered from a <see cref="OneToManyRelationshipMetadata"/>
        /// where the referenced and referencing entity are the same (self-referential relationship).
        /// Prefers relationships flagged as hierarchical; if the SDK surface does not expose
        /// <c>IsHierarchical</c> on older assemblies, all self-referential parental 1:N relationships
        /// are treated as hierarchical.
        /// </summary>
        internal void RegisterHierarchyFromRelationshipMetadata(OneToManyRelationshipMetadata rel)
        {
            if (rel == null) return;
            if (!string.Equals(rel.ReferencedEntity, rel.ReferencingEntity, StringComparison.OrdinalIgnoreCase))
            {
                return; // Not self-referential.
            }
            if (string.IsNullOrEmpty(rel.ReferencingEntity) || string.IsNullOrEmpty(rel.ReferencingAttribute))
            {
                return;
            }

            // If IsHierarchical is available via reflection and is explicitly false, skip.
            try
            {
                var prop = typeof(OneToManyRelationshipMetadata).GetProperty(
                    "IsHierarchical", BindingFlags.Public | BindingFlags.Instance);
                if (prop != null)
                {
                    var val = prop.GetValue(rel);
                    if (val is bool b && !b)
                    {
                        return; // Explicitly non-hierarchical; skip.
                    }
                }
            }
            catch
            {
                // Reflection failed; treat as hierarchical (safe default).
            }

            AddSelfReferentialHierarchy(rel.ReferencingEntity, rel.ReferencingAttribute);
        }

        /// <summary>
        /// Validates that the entity being written does not introduce a cycle in any registered
        /// hierarchical self-referential lookup.  Throws <see cref="FaultException"/> (string
        /// message form, matching Dataverse HTTP 400 behavior) if a loop is detected.
        /// This method is INERT when no hierarchy lookup is registered for the entity type.
        /// </summary>
        /// <param name="record">The entity about to be created or updated.</param>
        internal void ValidateNoHierarchyCycle(Entity record)
        {
            if (record == null) return;
            if (!_hierarchyLookups.TryGetValue(record.LogicalName, out var attrs)) return;

            // Build a read view of the entity's own current stored state (for updates we need the
            // existing Id so the walk starts from the proposed parent, not the record itself).
            var recordId = record.Id;
            if (recordId == Guid.Empty) return; // Can't detect a cycle without an Id.

            foreach (var attr in attrs)
            {
                if (!record.Attributes.ContainsKey(attr)) continue;

                var parentRef = record.GetAttributeValue<EntityReference>(attr);
                if (parentRef == null) continue; // Null parent → no cycle possible.

                var proposedParentId = parentRef.Id;
                if (proposedParentId == Guid.Empty) continue;

                // Direct self-reference: A.parent = A.
                if (proposedParentId == recordId)
                {
                    throw new FaultException(
                        $"Creating this parental association would create a loop in {record.LogicalName} hierarchy.");
                }

                // Transitive loop: walk up the ancestry chain.
                var visited = new HashSet<Guid> { recordId };
                var currentId = proposedParentId;

                while (currentId != Guid.Empty)
                {
                    // A constraint check: an ancestor another transaction is re-parenting is waited for, so
                    // two transactions closing a loop from both ends cannot both pass.
                    var ancestor = ConstraintRow(record.LogicalName, currentId);
                    if (ancestor == null)
                    {
                        break; // Ancestor doesn't exist in store; chain ends here.
                    }

                    // Cycle termination: if ancestor's id is the record we're writing.
                    if (ancestor.Id == recordId)
                    {
                        throw new FaultException(
                            $"Creating this parental association would create a loop in {record.LogicalName} hierarchy.");
                    }

                    if (visited.Contains(ancestor.Id))
                    {
                        break; // Pre-existing cycle in stored data (anomaly); stop to avoid infinite loop.
                    }
                    visited.Add(ancestor.Id);

                    var nextRef = ancestor.GetAttributeValue<EntityReference>(attr);
                    currentId = nextRef?.Id ?? Guid.Empty;
                }
            }
        }

        // Shared across one cascade chain so recursive child deletes terminate cycles.
        [ThreadStatic]
        private static HashSet<Guid> _cascadeVisited;
    }
}
