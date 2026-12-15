using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executes AssociateRequest: N:N creates an intersect record, 1:N sets the lookup on each related record.
    /// </summary>
    public class AssociateRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>Whether the request is an AssociateRequest.</summary>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is AssociateRequest;
        }

        /// <summary>Associates the related records with the target.</summary>
        /// <exception cref="Exception">The relationship is not in the metadata cache, or the target is null.</exception>
        /// <exception cref="FaultException{OrganizationServiceFault}">A record is in an elastic table, or an N:N record does not exist.</exception>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var associateRequest = request as AssociateRequest;
            var service = ctx.GetOrganizationService();

            if (associateRequest == null)
            {
                throw new Exception("Only associate request can be processed!");
            }

            var fakeRelationShip = ExecutorHelpers.GetRelationship(ctx, "AssociateRequest", associateRequest.Target,
                associateRequest.RelatedEntities, associateRequest.Relationship, "Association without target is invalid!");

            // The Associate steps run around the request (in a deep insert, neither they nor a level are added).
            var inputs = new ParameterCollection
            {
                { "Target", associateRequest.Target },
                { "Relationship", associateRequest.Relationship },
                { "RelatedEntities", associateRequest.RelatedEntities },
            };
            ctx.RunMessageSteps("Associate", null, inputs, () =>
            {
                var level = ctx.NewMessageLevel("Associate", inputs);
                foreach (var relatedEntityReference in associateRequest.RelatedEntities)
                {
                    var targetId = ExecutorHelpers.ResolveId(ctx, associateRequest.Target);
                    var relatedEntityId = ExecutorHelpers.ResolveId(ctx, relatedEntityReference);

                    if (fakeRelationShip.RelationshipType == XrmFakedRelationship.enmFakeRelationshipType.ManyToMany)
                    {
                        var isFrom1to2 = ExecutorHelpers.IsFrom1To2(fakeRelationShip, associateRequest.Target, relatedEntityReference);
                        var fromAttribute = isFrom1to2 ? fakeRelationShip.Entity1Attribute : fakeRelationShip.Entity2Attribute;
                        var toAttribute = isFrom1to2 ? fakeRelationShip.Entity2Attribute : fakeRelationShip.Entity1Attribute;
                        var fromEntityName = isFrom1to2 ? fakeRelationShip.Entity1LogicalName : fakeRelationShip.Entity2LogicalName;
                        var toEntityName = isFrom1to2 ? fakeRelationShip.Entity2LogicalName : fakeRelationShip.Entity1LogicalName;

                        Action checkRecordsExist = () =>
                        {
                            if (!RecordExists(ctx, fromEntityName, targetId))
                            {
                                throw RecordDoesNotExist(fromEntityName, targetId);
                            }

                            if (!RecordExists(ctx, toEntityName, relatedEntityId))
                            {
                                throw RecordDoesNotExist(toEntityName, relatedEntityId);
                            }
                        };
                        checkRecordsExist();

                        var association = new Entity(fakeRelationShip.IntersectEntity)
                        {
                            Attributes = new AttributeCollection
                            {
                                { fromAttribute, targetId },
                                { toAttribute, relatedEntityId }
                            }
                        };

                        // The intersect row is written without Create steps: Dataverse runs only the Associate steps.
                        // With transactions simulated both records are checked again in the same step as the write, as
                        // a foreign key would, so a record deleted by another transaction meanwhile cannot be left
                        // associated.
                        ctx.CreateRecordWithoutPipeline(association, ctx.UseTransactionSimulation ? checkRecordsExist : null);
                    }
                    else
                    {
                        // 1:N: the child's Update runs one level deeper, under the Associate context. The child is the
                        // referencing record, whether the request names it as target or related record.
                        // The lookup stores the parent's resolved id, also when the request names the parent by key.
                        var targetIsChild = ExecutorHelpers.TargetIsChild(fakeRelationShip, associateRequest.Relationship, associateRequest.Target, relatedEntityReference);
                        var entityToUpdate = targetIsChild
                            ? new Entity(associateRequest.Target.LogicalName) { Id = targetId }
                            : new Entity(relatedEntityReference.LogicalName) { Id = relatedEntityId };
                        entityToUpdate[fakeRelationShip.Entity2Attribute] = targetIsChild
                            ? new EntityReference(relatedEntityReference.LogicalName, relatedEntityId)
                            : new EntityReference(associateRequest.Target.LogicalName, targetId);
                        ctx.AsChildOf(level, () => service.Update(entityToUpdate), internalWork: false);
                    }
                }
            });

            return new AssociateResponse();
        }

        // Dataverse reports a missing record as an ObjectDoesNotExist fault.
        private static FaultException<OrganizationServiceFault> RecordDoesNotExist(string logicalName, Guid id)
        {
            return FakeOrganizationServiceFault.Create(ErrorCodes.ObjectDoesNotExist,
                string.Format("{0} with Id {1} doesn't exist", logicalName, id.ToString()));
        }

        private static bool RecordExists(XrmFakedContext ctx, string logicalName, Guid id)
        {
            // With transactions simulated this is a constraint check, as a foreign key on the intersect row: it
            // waits for a record another transaction is creating or deleting.
            return ctx.UseTransactionSimulation
                ? ctx.ConstraintRow(logicalName, id) != null
                : ctx.CreateQuery(logicalName).Where(e => e.Id == id).FirstOrDefault() != null;
        }

        /// <summary>Returns typeof(AssociateRequest).</summary>
        public Type GetResponsibleRequestType()
        {
            return typeof(AssociateRequest);
        }
    }
}
