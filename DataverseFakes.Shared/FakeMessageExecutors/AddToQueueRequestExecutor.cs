using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Fake message executor for AddToQueueRequest
    /// </summary>
    public class AddToQueueRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can execute the given request
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <returns>True if the request is AddToQueueRequest</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is AddToQueueRequest;
        }

        /// <summary>
        /// Executes the AddToQueueRequest
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <param name="ctx">The faked context</param>
        /// <returns>AddToQueueResponse</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var addToQueueRequest = (AddToQueueRequest)request;

            var target = addToQueueRequest.Target;
            var destinationQueueId = addToQueueRequest.DestinationQueueId;
            var queueItemProperties = addToQueueRequest.QueueItemProperties;

            if (target == null)
            {
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Can not add to queue without target");
            }

            if (destinationQueueId == Guid.Empty)
            {
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Can not add to queue without destination queue");
            }

            var service = ctx.GetOrganizationService();

            // CRM updates existing queue item if one already exists for a given objectid
            var existingQueueItem = service.RetrieveMultiple(new QueryExpression
            {
                EntityName = "queueitem",
                ColumnSet = new ColumnSet(true),
                Criteria = new FilterExpression
                {
                    Conditions =
                        {
                            new ConditionExpression("objectid", ConditionOperator.Equal, target.Id)
                        }
                }
            }).Entities.FirstOrDefault();

            var createQueueItem = existingQueueItem ?? new Entity
            {
                LogicalName = "queueitem",
                // QueueItemProperties are used for initializing new queueitems
                Attributes = queueItemProperties?.Attributes
            };

            createQueueItem["queueid"] = new EntityReference("queue", destinationQueueId);
            createQueueItem["objectid"] = target;

            // As in Dataverse, the queue item's Create steps run with the AddToQueue context as ParentContext.
            var guid = Guid.Empty;
            ctx.AsPartOfMessage("AddToQueue", "queueitem", Guid.Empty, request.Parameters,
                () => guid = service.Create(createQueueItem));

            return new AddToQueueResponse()
            {
                ResponseName = "AddToQueue",
                Results = new ParameterCollection { { "QueueItemId", guid } }
            };
        }

        /// <summary>
        /// Gets the type of request this executor is responsible for
        /// </summary>
        /// <returns>The type of AddToQueueRequest</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(AddToQueueRequest);
        }
    }
}