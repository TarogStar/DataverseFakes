using System;
using System.Collections.Generic;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.UpsertRequestTests
{
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
    public class UpsertKeyMovedBetweenLookupsTests
    {
        /// <summary>
        /// A stored key value that, after its second comparison, swaps the keys of two records: the two
        /// comparisons are the Upsert's own lookup of the key, so the swap lands before any later lookup of it.
        /// </summary>
        private sealed class KeySwapper
        {
            private readonly Func<int> _calls;
            private readonly Action _swap;

            public string Value;

            public KeySwapper(string value, Func<int> calls, Action swap)
            {
                Value = value;
                _calls = calls;
                _swap = swap;
            }

            public override bool Equals(object other)
            {
                var matches = string.Equals(Value, other as string, StringComparison.Ordinal);
                if (_calls() == 2)
                {
                    _swap();
                }
                return matches;
            }

            public override int GetHashCode()
            {
                return Value.GetHashCode();
            }
        }

        [Fact]
        public void Upsert_updates_the_record_its_key_resolved_to_even_if_the_key_moves_before_Update_looks_it_up()
        {
            var context = new XrmFakedContext();
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "new_code" } } });
            context.SetEntityMetadata(metadata);

            var calls = 0;
            KeySwapper first = null, second = null;
            Guid aId = Guid.NewGuid(), bId = Guid.NewGuid();
            Action swap = () =>
            {
                // The key moves from a to b; plain values again, so the Update can copy the records.
                var moved = first.Value;
                first.Value = second.Value;
                second.Value = moved;
                context.Data["new_item"][aId]["new_code"] = first.Value;
                context.Data["new_item"][bId]["new_code"] = second.Value;
            };
            Func<int> count = () => ++calls;
            first = new KeySwapper("K", count, swap);
            second = new KeySwapper("other", count, swap);
            var a = new Entity("new_item", aId) { ["new_name"] = "a" };
            var b = new Entity("new_item", bId) { ["new_name"] = "b" };
            context.Initialize(new List<Entity> { a, b });
            // Put the swapping values in the store directly: they are not a type the fake copies.
            context.Data["new_item"][a.Id]["new_code"] = first;
            context.Data["new_item"][b.Id]["new_code"] = second;

            var target = new Entity("new_item") { ["new_name"] = "updated" };
            target.KeyAttributes.Add("new_code", "K");
            var response = (UpsertResponse)context.GetOrganizationService().Execute(new UpsertRequest { Target = target });

            Assert.False(response.RecordCreated);
            Assert.Equal(a.Id, response.Target.Id);
            Assert.Equal("updated", context.Data["new_item"][a.Id]["new_name"]);
            Assert.Equal("b", context.Data["new_item"][b.Id]["new_name"]);
        }
    }
#endif
}
