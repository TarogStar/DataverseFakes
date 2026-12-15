using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Extensions;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Registering a step with images and configuration through <see cref="PluginStepRegistration"/>.
    /// Tests in one class run one at a time, so the plugins below report through static fields.
    /// </summary>
    public class PluginStepRegistrationTests
    {
        private const int ProjectCode = 10600;

        public class ImageCapturePlugin : IPlugin
        {
            public static EntityImageCollection PreImages;
            public static EntityImageCollection PostImages;
            public static int Runs;

            public void Execute(IServiceProvider serviceProvider)
            {
                var ctx = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                PreImages = ctx.PreEntityImages;
                PostImages = ctx.PostEntityImages;
                Runs++;
            }
        }

        public class TwoStringConfigPlugin : IPlugin
        {
            public static string Unsecure;
            public static string Secure;
            private readonly string _unsecure;
            private readonly string _secure;

            public TwoStringConfigPlugin(string unsecureConfiguration, string secureConfiguration)
            {
                _unsecure = unsecureConfiguration;
                _secure = secureConfiguration;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                Unsecure = _unsecure;
                Secure = _secure;
            }
        }

        public class OneStringConfigPlugin : IPlugin
        {
            public static string Unsecure;
            private readonly string _unsecure;

            public OneStringConfigPlugin(string unsecureConfiguration)
            {
                _unsecure = unsecureConfiguration;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                Unsecure = _unsecure;
            }
        }

        public class ThrowingConstructorPlugin : IPlugin
        {
            public ThrowingConstructorPlugin(string unsecureConfiguration)
            {
                throw new InvalidPluginExecutionException("bad configuration: " + unsecureConfiguration);
            }

            public void Execute(IServiceProvider serviceProvider)
            {
            }
        }

        private readonly XrmFakedContext _context = new XrmFakedContext { UsePipelineSimulation = true };
        private readonly IOrganizationService _service;
        private readonly Guid _id = Guid.NewGuid();

        public PluginStepRegistrationTests()
        {
            var metadata = new EntityMetadata { LogicalName = "new_project" };
            metadata.SetFieldValue("ObjectTypeCode", ProjectCode);
            _context.InitializeMetadata(metadata);
            _context.Initialize(new List<Entity>
            {
                new Entity("new_project", _id) { ["new_name"] = "before", ["new_code"] = "C1", ["new_notes"] = "n" }
            });
            ImageCapturePlugin.PreImages = null;
            ImageCapturePlugin.PostImages = null;
            ImageCapturePlugin.Runs = 0;
            _service = _context.GetOrganizationService();
        }

        private void UpdateName()
        {
            _service.Update(new Entity("new_project", _id) { ["new_name"] = "after" });
        }

        [Fact]
        public void A_step_gets_its_named_images_limited_to_their_attributes_instead_of_the_defaults()
        {
            var registration = new PluginStepRegistration("Update") { PrimaryEntityLogicalName = "new_project" };
            registration.Images.Add(new PluginStepImage("Before", PluginStepImageType.PreImage, "new_name"));
            registration.Images.Add(new PluginStepImage("After", PluginStepImageType.PostImage, "new_name", "new_code"));
            _context.RegisterPluginStep<ImageCapturePlugin>(registration);

            UpdateName();

            Assert.Equal(1, ImageCapturePlugin.Runs);
            Assert.False(ImageCapturePlugin.PreImages.Contains("PreImage"));
            Assert.False(ImageCapturePlugin.PostImages.Contains("PostImage"));
            var before = ImageCapturePlugin.PreImages["Before"];
            Assert.Equal(_id, before.Id);
            Assert.Equal(new[] { "new_name" }, before.Attributes.Keys.ToArray());
            Assert.Equal("before", before.GetAttributeValue<string>("new_name"));
            var after = ImageCapturePlugin.PostImages["After"];
            Assert.Equal(new[] { "new_code", "new_name" }, after.Attributes.Keys.OrderBy(k => k).ToArray());
            Assert.Equal("after", after.GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void An_image_of_type_Both_without_attributes_gives_full_pre_and_post_images_under_one_name()
        {
            var registration = new PluginStepRegistration("Update") { PrimaryEntityLogicalName = "new_project" };
            registration.Images.Add(new PluginStepImage("Image", PluginStepImageType.Both));
            _context.RegisterPluginStep<ImageCapturePlugin>(registration);

            UpdateName();

            Assert.Equal("before", ImageCapturePlugin.PreImages["Image"].GetAttributeValue<string>("new_name"));
            Assert.Equal("n", ImageCapturePlugin.PreImages["Image"].GetAttributeValue<string>("new_notes"));
            Assert.Equal("after", ImageCapturePlugin.PostImages["Image"].GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void A_pre_operation_step_gets_its_pre_image_and_no_post_image()
        {
            var registration = new PluginStepRegistration("Update")
            {
                PrimaryEntityLogicalName = "new_project",
                Stage = ProcessingStepStage.Preoperation
            };
            registration.Images.Add(new PluginStepImage("Image", PluginStepImageType.PreImage));
            _context.RegisterPluginStep<ImageCapturePlugin>(registration);

            UpdateName();

            Assert.True(ImageCapturePlugin.PreImages.Contains("Image"));
            Assert.Empty(ImageCapturePlugin.PostImages);
        }

        [Fact]
        public void A_plugin_receives_unsecure_and_secure_configuration_through_its_two_string_constructor()
        {
            var stepId = _context.RegisterPluginStep<TwoStringConfigPlugin>(new PluginStepRegistration("Update")
            {
                PrimaryEntityLogicalName = "new_project",
                UnsecureConfiguration = "<config>unsecure</config>",
                SecureConfiguration = "secret"
            });

            UpdateName();

            Assert.Equal("<config>unsecure</config>", TwoStringConfigPlugin.Unsecure);
            Assert.Equal("secret", TwoStringConfigPlugin.Secure);
            Assert.Equal("<config>unsecure</config>",
                _context.CreateQuery("sdkmessageprocessingstep").Single(s => s.Id == stepId).GetAttributeValue<string>("configuration"));
        }

        [Fact]
        public void A_plugin_with_a_one_string_constructor_receives_the_unsecure_configuration()
        {
            _context.RegisterPluginStep<OneStringConfigPlugin>(new PluginStepRegistration("Update")
            {
                PrimaryEntityLogicalName = "new_project",
                UnsecureConfiguration = "only-unsecure"
            });

            UpdateName();

            Assert.Equal("only-unsecure", OneStringConfigPlugin.Unsecure);
        }

        [Fact]
        public void Configuration_for_a_plugin_that_cannot_receive_it_is_rejected()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _context.RegisterPluginStep<ImageCapturePlugin>(
                new PluginStepRegistration("Update") { PrimaryEntityLogicalName = "new_project", UnsecureConfiguration = "x" }));
            Assert.Contains("constructor", ex.Message);
        }

        [Fact]
        public void A_factory_registration_keeps_its_images_and_records_the_configuration()
        {
            var registration = new PluginStepRegistration("Update")
            {
                PrimaryEntityLogicalName = "new_project",
                UnsecureConfiguration = "u"
            };
            registration.Images.Add(new PluginStepImage("Before", PluginStepImageType.PreImage, "new_code"));
            var stepId = _context.RegisterPluginStep(registration, () => new ImageCapturePlugin());

            UpdateName();

            Assert.Equal("C1", ImageCapturePlugin.PreImages["Before"].GetAttributeValue<string>("new_code"));
            Assert.Equal("u", _context.CreateQuery("sdkmessageprocessingstep").Single(s => s.Id == stepId).GetAttributeValue<string>("configuration"));
        }

        [Theory]
        [InlineData("Create", PluginStepImageType.PreImage, ProcessingStepStage.Postoperation)]
        [InlineData("Delete", PluginStepImageType.PostImage, ProcessingStepStage.Postoperation)]
        [InlineData("Update", PluginStepImageType.PostImage, ProcessingStepStage.Preoperation)]
        [InlineData("Update", PluginStepImageType.Both, ProcessingStepStage.Prevalidation)]
        public void Image_registrations_Dataverse_rejects_are_rejected(string message, PluginStepImageType type, ProcessingStepStage stage)
        {
            var registration = new PluginStepRegistration(message) { PrimaryEntityLogicalName = "new_project", Stage = stage };
            registration.Images.Add(new PluginStepImage("Image", type));

            Assert.Throws<InvalidOperationException>(() => _context.RegisterPluginStep<ImageCapturePlugin>(registration));
        }

        [Fact]
        public void Two_images_with_the_same_name_are_rejected()
        {
            var registration = new PluginStepRegistration("Update") { PrimaryEntityLogicalName = "new_project" };
            registration.Images.Add(new PluginStepImage("Image", PluginStepImageType.PreImage));
            registration.Images.Add(new PluginStepImage("image", PluginStepImageType.PostImage));

            Assert.Throws<InvalidOperationException>(() => _context.RegisterPluginStep<ImageCapturePlugin>(registration));
        }

        [Fact]
        public void A_Delete_step_fires_for_a_late_bound_table_with_its_pre_image()
        {
            var registration = new PluginStepRegistration("Delete") { PrimaryEntityLogicalName = "new_project" };
            registration.Images.Add(new PluginStepImage("Deleted", PluginStepImageType.PreImage, "new_name"));
            _context.RegisterPluginStep<ImageCapturePlugin>(registration);

            _service.Delete("new_project", _id);

            Assert.Equal(1, ImageCapturePlugin.Runs);
            Assert.Equal("before", ImageCapturePlugin.PreImages["Deleted"].GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void A_Delete_step_for_every_table_does_not_fire_when_Disassociate_removes_the_intersect_row()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            context.AddManyToMany("new_a_b", "new_a", "new_b");
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_a", aId), new Entity("new_b", bId) });
            var service = context.GetOrganizationService();
            var related = new EntityReferenceCollection { new EntityReference("new_b", bId) };
            service.Associate("new_a", aId, new Relationship("new_a_b"), related);
            context.RegisterPluginStep<ImageCapturePlugin>(new PluginStepRegistration("Delete"));

            service.Disassociate("new_a", aId, new Relationship("new_a_b"), related);

            Assert.Empty(context.CreateQuery("new_a_b"));
            Assert.Equal(0, ImageCapturePlugin.Runs);
        }

        [Fact]
        public void A_late_bound_table_registered_by_name_without_metadata_is_matched_by_its_logical_name()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            var id = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_plain", id), new Entity("new_other", Guid.NewGuid()) });
            context.RegisterPluginStep<ImageCapturePlugin>(new PluginStepRegistration("Update") { PrimaryEntityLogicalName = "new_plain" });
            var service = context.GetOrganizationService();

            service.Update(new Entity("new_plain", id) { ["new_name"] = "x" });
            service.Update(new Entity("new_other", context.CreateQuery("new_other").Single().Id) { ["new_name"] = "x" });

            Assert.Equal(1, ImageCapturePlugin.Runs);
        }

        [Fact]
        public void An_exception_from_the_plugin_constructor_surfaces_as_itself()
        {
            _context.RegisterPluginStep<ThrowingConstructorPlugin>(new PluginStepRegistration("Update")
            {
                PrimaryEntityLogicalName = "new_project",
                UnsecureConfiguration = "x"
            });
            _context.WrapPluginExceptionsInFaults = false;

            var ex = Assert.ThrowsAny<Exception>(() => UpdateName());

            Assert.IsType<InvalidPluginExecutionException>(ex);
            Assert.Equal("bad configuration: x", ex.Message);
        }

        [Fact]
        public void A_step_for_another_table_does_not_fire()
        {
            _context.RegisterPluginStep<ImageCapturePlugin>(new PluginStepRegistration("Update") { PrimaryEntityTypeCode = ProjectCode + 1 });

            UpdateName();

            Assert.Equal(0, ImageCapturePlugin.Runs);
        }
    }
}
