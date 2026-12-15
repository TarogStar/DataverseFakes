using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests
{
    /// <summary>
    /// Column value checks on a standard table, as verified against a live Dataverse org.
    /// </summary>
    public class StandardColumnValidationTests
    {
        private const string TooLongMessage = "A validation error occurred.  The length of the 'new_name' attribute of the 'new_item' entity " +
            "exceeded the maximum allowed length of '100'.";

        private static XrmFakedContext Context(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
                new IntegerAttributeMetadata { LogicalName = "new_score", MinValue = 0, MaxValue = 10 },
                new DecimalAttributeMetadata { LogicalName = "new_amount", MinValue = -1.5m, MaxValue = 2.5m },
            });
            context.InitializeMetadata(metadata);
            return context;
        }

        private static void AssertTooLong(FaultException<OrganizationServiceFault> fault)
        {
            Assert.Equal(unchecked((int)0x80044331), fault.Detail.ErrorCode);
            Assert.Equal(TooLongMessage, fault.Detail.Message);
            Assert.Equal(TooLongMessage, fault.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_too_long_text_fails_a_single_Create_a_CreateMultiple_and_a_single_Update(bool transactions)
        {
            var context = Context(transactions);
            var service = context.GetOrganizationService();
            var id = service.Create(new Entity("new_item") { ["new_name"] = "ok" });
            var tooLong = new string('x', 150);

            AssertTooLong(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_name"] = tooLong })));
            AssertTooLong(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_name"] = "ok" }, new Entity("new_item") { ["new_name"] = tooLong }),
            })));
            AssertTooLong(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_name"] = tooLong })));

            Assert.Equal("ok", context.CreateQuery("new_item").Single().GetAttributeValue<string>("new_name"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_number_out_of_range_fails_a_write(bool transactions)
        {
            var context = Context(transactions);
            var service = context.GetOrganizationService();
            var id = service.Create(new Entity("new_item") { ["new_score"] = 10, ["new_amount"] = 2.5m });

            var integer = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_score"] = -1 }));
            var dec = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_amount"] = 2.75m }),
            }));

            Assert.Equal(unchecked((int)0x8004432F), integer.Detail.ErrorCode);
            Assert.Equal("A validation error occurred. The value -1 of 'new_score' on record of type 'new_item' is outside the valid range. " +
                "Minimum Value: 0, Maximum value: 10", integer.Detail.Message);
            Assert.Equal((int)ErrorCodes.DecimalValueOutOfRange, dec.Detail.ErrorCode);
            Assert.Equal("A validation error occurred for new_item.new_amount. The value 2.75 of type System.Decimal is outside the valid range(-1.5 to 2.5).",
                dec.Detail.Message);
            Assert.Equal(10, context.CreateQuery("new_item").Single().GetAttributeValue<int>("new_score"));
        }
    }
}
