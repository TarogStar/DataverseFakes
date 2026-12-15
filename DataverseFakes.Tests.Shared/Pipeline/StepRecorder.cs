using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Records the contexts of the steps it is registered on, in the order they run, for the ParentContext and
    /// merged-pipeline tests. Each test has its own recorder, so test classes can run in parallel.
    /// </summary>
    public sealed class StepRecorder
    {
        public sealed class Seen
        {
            public string Label;
            public IPluginExecutionContext Context;
            public IPluginExecutionContext4 Context4 => (IPluginExecutionContext4)Context;
            public Entity Target => Context.InputParameters.Contains("Target") ? Context.InputParameters["Target"] as Entity : null;
            public EntityCollection Targets => Context.InputParameters.Contains("Targets") ? (EntityCollection)Context.InputParameters["Targets"] : null;
        }

        private sealed class Plugin : IPlugin
        {
            private readonly StepRecorder _recorder;
            private readonly string _label;

            public Plugin(StepRecorder recorder, string label)
            {
                _recorder = recorder;
                _label = label;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                lock (_recorder.All)
                {
                    _recorder.All.Add(new Seen { Label = _label, Context = context });
                }
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                _recorder.Also?.Invoke(_label, context, factory.CreateOrganizationService(context.UserId));
            }
        }

        public readonly List<Seen> All = new List<Seen>();

        /// <summary>Runs after a step is recorded: (label, context, service).</summary>
        public Action<string, IPluginExecutionContext, IOrganizationService> Also;

        public XrmFakedContext Context { get; }

        public StepRecorder(bool transactions = false)
        {
            Context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = transactions };
        }

        /// <summary>Registers a step; its label defaults to "message/stage".</summary>
        public StepRecorder On(string message, ProcessingStepStage stage = ProcessingStepStage.Preoperation, string table = null,
            ProcessingStepMode mode = ProcessingStepMode.Synchronous, string label = null, string filteringAttributes = null,
            int rank = 1, int? typeCode = null, params PluginStepImage[] images)
        {
            var registration = new PluginStepRegistration(message)
            {
                PrimaryEntityLogicalName = table,
                Stage = stage,
                Mode = mode,
                FilteringAttributes = filteringAttributes?.Split(','),
                Rank = rank,
                PrimaryEntityTypeCode = typeCode,
            };
            foreach (var image in images)
            {
                registration.Images.Add(image);
            }

            var name = label ?? message + "/" + (int)stage;
            Context.RegisterPluginStep<IPlugin>(registration, () => new Plugin(this, name));
            return this;
        }

        /// <summary>Initializes <paramref name="count"/> new_item records and returns their ids.</summary>
        public Guid[] SeedItems(int count = 1)
        {
            var ids = Enumerable.Range(0, count).Select(i => Guid.NewGuid()).ToArray();
            Context.Initialize(ids.Select(id => new Entity("new_item", id)).ToList());
            return ids;
        }

        public static EntityCollection Items(params Entity[] entities)
        {
            return new EntityCollection(entities.ToList()) { EntityName = "new_item" };
        }

        public IEnumerable<Seen> Labelled(string label)
        {
            return All.Where(s => s.Label == label);
        }

        public Seen Single(string label)
        {
            return All.Single(s => s.Label == label);
        }

        /// <summary>The ParentContext chain as "message/stage/depth" from the nearest parent outwards.</summary>
        public static string Chain(IPluginExecutionContext context)
        {
            var levels = new List<string>();
            for (var parent = context.ParentContext; parent != null; parent = parent.ParentContext)
            {
                levels.Add($"{parent.MessageName}/{parent.Stage}/d{parent.Depth}");
            }
            return levels.Count == 0 ? "(none)" : string.Join(" <- ", levels);
        }
    }
}
