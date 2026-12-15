using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ColumnValidation
{
    /// <summary>
    /// Number range checks on a standard table, as verified against a live Dataverse org: a whole number faults with
    /// 0x8004432F, a decimal, double or currency value with 0x80044330 and a differently worded message, and a big
    /// integer is never range checked.
    /// </summary>
    public class NumberRangeValidationTests
    {
        private const int IntegerOutOfRange = unchecked((int)0x8004432F);
        private const int DecimalOutOfRange = unchecked((int)0x80044330);

        private static IOrganizationService Service(bool transactions, out XrmFakedContext context)
        {
            context = new XrmFakedContext { UseTransactionSimulation = transactions };
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new IntegerAttributeMetadata { LogicalName = "new_score", MinValue = 0, MaxValue = 10 },
                new DecimalAttributeMetadata { LogicalName = "new_amount", MinValue = 0m, MaxValue = 10m },
                new DoubleAttributeMetadata { LogicalName = "new_ratio", MinValue = 0d, MaxValue = 10d },
                new MoneyAttributeMetadata { LogicalName = "new_price", MinValue = 0d, MaxValue = 10d },
                new BigIntAttributeMetadata { LogicalName = "new_big" },
            });
            context.InitializeMetadata(metadata);
            return context.GetOrganizationService();
        }

        private static string DecimalMessage(string column, string value, string type) =>
            $"A validation error occurred for new_item.{column}. The value {value} of type {type} is outside the valid range(0 to 10).";

        private static void AssertFault(FaultException<OrganizationServiceFault> fault, int code, string message)
        {
            Assert.Equal(code, fault.Detail.ErrorCode);
            Assert.Equal(message, fault.Detail.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_whole_number_out_of_range_fails_a_single_Create_a_CreateMultiple_and_a_single_Update(bool transactions)
        {
            var service = Service(transactions, out var context);
            var id = service.Create(new Entity("new_item") { ["new_score"] = 10 });
            const string above = "A validation error occurred. The value 99 of 'new_score' on record of type 'new_item' is outside the valid range. Minimum Value: 0, Maximum value: 10";
            const string below = "A validation error occurred. The value -1 of 'new_score' on record of type 'new_item' is outside the valid range. Minimum Value: 0, Maximum value: 10";

            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_score"] = 99 })), IntegerOutOfRange, above);
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_score"] = 1 }, new Entity("new_item") { ["new_score"] = -1 }),
            })), IntegerOutOfRange, below);
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_score"] = -1 })), IntegerOutOfRange, below);

            Assert.Equal(10, context.CreateQuery("new_item").Single().GetAttributeValue<int>("new_score"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_decimal_out_of_range_fails_with_the_decimal_fault(bool transactions)
        {
            var service = Service(transactions, out _);
            var id = service.Create(new Entity("new_item") { ["new_amount"] = 10m });

            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_amount"] = 99.5m })),
                DecimalOutOfRange, DecimalMessage("new_amount", "99.5", "System.Decimal"));
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_amount"] = 99m }),
            })), DecimalOutOfRange, DecimalMessage("new_amount", "99", "System.Decimal"));
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_amount"] = -1m })),
                DecimalOutOfRange, DecimalMessage("new_amount", "-1", "System.Decimal"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_double_or_currency_out_of_range_fails_with_the_decimal_fault(bool transactions)
        {
            var service = Service(transactions, out _);
            var id = service.Create(new Entity("new_item") { ["new_ratio"] = 0d, ["new_price"] = new Money(10m) });

            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_ratio"] = 99.5d })),
                DecimalOutOfRange, DecimalMessage("new_ratio", "99.5", "System.Double"));
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_ratio"] = -1d })),
                DecimalOutOfRange, DecimalMessage("new_ratio", "-1", "System.Double"));
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_price"] = new Money(99m) })),
                DecimalOutOfRange, DecimalMessage("new_price", "99", "Microsoft.Xrm.Sdk.Money"));
            AssertFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_price"] = new Money(-1m) }),
            })), DecimalOutOfRange, DecimalMessage("new_price", "-1", "Microsoft.Xrm.Sdk.Money"));
        }

        [Fact]
        public void A_bound_with_decimals_is_shown_without_trailing_zeros()
        {
            var context = new XrmFakedContext();
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new DecimalAttributeMetadata { LogicalName = "new_amount", MinValue = -1.50m, MaxValue = 2.50m },
            });
            context.InitializeMetadata(metadata);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Create(new Entity("new_item") { ["new_amount"] = 2.75m }));

            AssertFault(fault, DecimalOutOfRange, "A validation error occurred for new_item.new_amount. The value 2.75 of type System.Decimal is outside the valid range(-1.5 to 2.5).");
        }

        [Fact]
        public void A_big_integer_is_never_range_checked()
        {
            var context = new XrmFakedContext();
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            var big = new BigIntAttributeMetadata { LogicalName = "new_big" };
            big.SetSealedPropertyValue("MinValue", (long?)0);
            big.SetSealedPropertyValue("MaxValue", (long?)10);
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[] { big });
            context.InitializeMetadata(metadata);
            var service = context.GetOrganizationService();

            var id = service.Create(new Entity("new_item") { ["new_big"] = long.MaxValue });
            service.Update(new Entity("new_item", id) { ["new_big"] = long.MinValue });

            Assert.Equal(long.MinValue, context.CreateQuery("new_item").Single().GetAttributeValue<long>("new_big"));
        }
    }
}
