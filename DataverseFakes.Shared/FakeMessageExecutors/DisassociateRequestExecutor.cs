using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executes DisassociateRequest: N:N deletes the intersect record, 1:N clears the lookup on each related record.
    /// </summary>
    public class DisassociateRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>Whether the request is a DisassociateRequest.</summary>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is DisassociateRequest;
        }

        /// <summary>Disassociates the related records from the target.</summary>
        /// <exception cref="Exception">The relationship is not in the metadata cache, or the target is null.</exception>
        /// <exception cref="FaultException{OrganizationServiceFault}">A record is in an elastic table.</exception>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var disassociateRequest = request as DisassociateRequest;
            var service = ctx.GetOrganizationService();

            if (disassociateRequest == null)
            {
                throw new Exception("Only disassociate request can be processed!");
            }

            var relationShip = ExecutorHelpers.GetRelationship(ctx, "DisassociateRequest", disassociateRequest.Target,
                disassociateRequest.RelatedEntities, disassociateRequest.Relationship, "Disassociation without target is invalid!");

            // The Disassociate steps run around the request.
            var inputs = new ParameterCollection
            {
                { "Target", disassociateRequest.Target },
                { "Relationship", disassociateRequest.Relationship },
                { "RelatedEntities", disassociateRequest.RelatedEntities },
            };
            ctx.RunMessageSteps("Disassociate", null, inputs, () =>
            {
                var level = ctx.NewMessageLevel("Disassociate", inputs);
                foreach (var relatedEntity in disassociateRequest.RelatedEntities)
                {
                    var targetId = ExecutorHelpers.ResolveId(ctx, disassociateRequest.Target);
                    var relatedEntityId = ExecutorHelpers.ResolveId(ctx, relatedEntity);

                    if (relationShip.RelationshipType == XrmFakedRelationship.enmFakeRelationshipType.OneToMany)
                    {
                        // 1:N: the child's lookup is cleared by an Update, one level deeper under the Disassociate context.
                        // The child is the referencing record, whether the request names it as target or related record.
                        var child = ExecutorHelpers.TargetIsChild(relationShip, disassociateRequest.Relationship, disassociateRequest.Target, relatedEntity)
                            ? new Entity(disassociateRequest.Target.LogicalName) { Id = targetId }
                            : new Entity(relatedEntity.LogicalName) { Id = relatedEntityId };
                        child[relationShip.Entity2Attribute] = null;
                        ctx.AsChildOf(level, () => service.Update(child), internalWork: false);
                        continue;
                    }

                    var isFrom1to2 = ExecutorHelpers.IsFrom1To2(relationShip, disassociateRequest.Target, relatedEntity);
                    var query = new QueryExpression(relationShip.IntersectEntity) { ColumnSet = new ColumnSet(true) };
                    query.Criteria.AddCondition(isFrom1to2 ? relationShip.Entity1Attribute : relationShip.Entity2Attribute,
                        ConditionOperator.Equal, targetId);
                    query.Criteria.AddCondition(isFrom1to2 ? relationShip.Entity2Attribute : relationShip.Entity1Attribute,
                        ConditionOperator.Equal, relatedEntityId);

                    var results = service.RetrieveMultiple(query);
                    if (results.Entities.Count == 1)
                    {
                        ctx.DeleteRecordWithoutPipeline(relationShip.IntersectEntity, results.Entities.First().Id);
                    }
                }
            });

            return new DisassociateResponse();
        }

        /// <summary>Returns typeof(DisassociateRequest).</summary>
        public Type GetResponsibleRequestType()
        {
            return typeof(DisassociateRequest);
        }
    }
}
