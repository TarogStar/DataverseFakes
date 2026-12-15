using DataverseFakes.Extensions;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>Registering plugin steps with images and configuration (<see cref="PluginStepRegistration"/>).</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        // Images registered per step; steps without an entry get the default images.
        private readonly ConcurrentDictionary<Guid, PluginStepImage[]> _stepImages = new ConcurrentDictionary<Guid, PluginStepImage[]>();

        /// <summary>Registers a plugin step as Dataverse does, with optional images and configuration.</summary>
        /// <remarks>
        /// Each execution creates the plugin through the constructor Dataverse would use, the first that exists of
        /// (string unsecureConfiguration, string secureConfiguration), (string unsecureConfiguration) and ().
        /// </remarks>
        /// <param name="registration">The step to register.</param>
        /// <returns>The id of the created sdkmessageprocessingstep record.</returns>
        /// <exception cref="InvalidOperationException">
        /// The registration is invalid (see <see cref="RegisterPluginStep{TPlugin}(PluginStepRegistration, Func{TPlugin})"/>),
        /// or it has configuration and the plugin has no constructor taking it.
        /// </exception>
        public Guid RegisterPluginStep<TPlugin>(PluginStepRegistration registration)
            where TPlugin : IPlugin
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }

            return RegisterPluginStep(registration, ConfiguredConstructor<TPlugin>(registration));
        }

        /// <summary>Registers a plugin step as Dataverse does, with optional images, creating the plugin with a factory.</summary>
        /// <remarks>The registration's configuration is only recorded on the step; pass it to the plugin in the factory.</remarks>
        /// <param name="registration">The step to register.</param>
        /// <param name="pluginFactory">Creates the plugin for each execution.</param>
        /// <returns>The id of the created sdkmessageprocessingstep record.</returns>
        /// <exception cref="InvalidOperationException">
        /// The registration is one Dataverse rejects:
        /// <list type="bullet">
        /// <item>no message;</item>
        /// <item>an image without a name, or two with the same name;</item>
        /// <item>a pre-image on Create, a post-image on Delete, or a post-image before post-operation.</item>
        /// </list>
        /// Or the table has no known object type code.
        /// </exception>
        public Guid RegisterPluginStep<TPlugin>(PluginStepRegistration registration, Func<TPlugin> pluginFactory)
            where TPlugin : IPlugin
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            if (pluginFactory == null)
            {
                throw new ArgumentNullException(nameof(pluginFactory));
            }

            var images = ValidateStepRegistration(registration);
            var stepId = RegisterPluginStepInternal<TPlugin>(
                registration.Message,
                registration.Stage,
                registration.Mode,
                registration.Rank,
                registration.FilteringAttributes,
                ResolveRegistrationTypeCode(registration),
                (id, step) =>
                {
                    _pluginFactories[id] = () => pluginFactory();
                    if (images.Length > 0)
                    {
                        _stepImages[id] = images;
                    }

                    // Record the unsecure configuration on the step record, as Dataverse stores it.
                    if (registration.UnsecureConfiguration != null)
                    {
                        step["configuration"] = registration.UnsecureConfiguration;
                    }
                });

            return stepId;
        }

        /// <summary>
        /// The images a step gets: its registered images projected from the record before and after the write, or,
        /// for a step registered without images, the whole record as "PreImage" and "PostImage".
        /// </summary>
        internal void BuildStepImages(Guid stepId, Entity preImage, Entity postImage,
            out EntityImageCollection pre, out EntityImageCollection post)
        {
            pre = new EntityImageCollection();
            post = new EntityImageCollection();

            PluginStepImage[] images;
            if (!_stepImages.TryGetValue(stepId, out images))
            {
                if (preImage != null)
                {
                    pre.Add("PreImage", preImage);
                }
                if (postImage != null)
                {
                    post.Add("PostImage", postImage);
                }
                return;
            }

            foreach (var image in images)
            {
                if (image.ImageType != PluginStepImageType.PostImage && preImage != null)
                {
                    pre.Add(image.Name, ProjectImage(preImage, image.Attributes));
                }
                if (image.ImageType != PluginStepImageType.PreImage && postImage != null)
                {
                    post.Add(image.Name, ProjectImage(postImage, image.Attributes));
                }
            }
        }

        private static Entity ProjectImage(Entity source, string[] attributes)
        {
            var image = source.Clone(source.GetType());
            if (attributes.Length == 0)
            {
                return image;
            }

            foreach (var name in image.Attributes.Keys.ToList())
            {
                if (!attributes.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    image.Attributes.Remove(name);
                }
            }
            foreach (var name in image.FormattedValues.Keys.ToList())
            {
                if (!image.Attributes.ContainsKey(name))
                {
                    image.FormattedValues.Remove(name);
                }
            }
            return image;
        }

        private static PluginStepImage[] ValidateStepRegistration(PluginStepRegistration registration)
        {
            if (string.IsNullOrWhiteSpace(registration.Message))
            {
                throw new InvalidOperationException("A plugin step registration needs a message.");
            }

            var images = registration.Images.ToArray();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var image in images)
            {
                if (image == null || string.IsNullOrWhiteSpace(image.Name))
                {
                    throw new InvalidOperationException("A plugin step image needs a name.");
                }
                if (!names.Add(image.Name))
                {
                    throw new InvalidOperationException($"The plugin step has more than one image named '{image.Name}'.");
                }

                var hasPre = image.ImageType != PluginStepImageType.PostImage;
                var hasPost = image.ImageType != PluginStepImageType.PreImage;
                if (hasPre && string.Equals(registration.Message, "Create", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Image '{image.Name}': a Create step cannot have a pre-image (the record does not exist yet).");
                }
                if (hasPre && string.Equals(registration.Message, "CreateMultiple", StringComparison.OrdinalIgnoreCase))
                {
                    // As Dataverse rejects the registration.
                    throw new InvalidOperationException("Message CreateMultiple does not support this image type.");
                }
                if (hasPost && string.Equals(registration.Message, "Delete", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Image '{image.Name}': a Delete step cannot have a post-image (the record no longer exists).");
                }
                if (hasPost && registration.Stage != ProcessingStepStage.Postoperation)
                {
                    throw new InvalidOperationException($"Image '{image.Name}': post-images are only available on post-operation steps.");
                }
            }
            return images;
        }

        // The step filter's table: the object type code when known, else the logical name, which the step
        // matcher also accepts (as Dataverse stores entity name columns).
        private object ResolveRegistrationTypeCode(PluginStepRegistration registration)
        {
            if (registration.PrimaryEntityTypeCode.HasValue)
            {
                return registration.PrimaryEntityTypeCode.Value;
            }
            if (string.IsNullOrWhiteSpace(registration.PrimaryEntityLogicalName))
            {
                return null;
            }

            var entity = StepFilterEntity(null, registration.PrimaryEntityLogicalName);
            return (object)GetEntityTypeCode(entity) ?? registration.PrimaryEntityLogicalName;
        }

        private static Func<TPlugin> ConfiguredConstructor<TPlugin>(PluginStepRegistration registration)
            where TPlugin : IPlugin
        {
            // Copied now, so later changes to the registration object do not affect the step.
            var unsecure = registration.UnsecureConfiguration;
            var secure = registration.SecureConfiguration;
            var type = typeof(TPlugin);

            var withBoth = type.GetConstructor(new[] { typeof(string), typeof(string) });
            if (withBoth != null)
            {
                return () => Construct<TPlugin>(withBoth, unsecure, secure);
            }

            var withUnsecure = type.GetConstructor(new[] { typeof(string) });
            if (withUnsecure != null)
            {
                return () => Construct<TPlugin>(withUnsecure, unsecure);
            }

            var parameterless = type.GetConstructor(Type.EmptyTypes);
            if (parameterless == null)
            {
                throw new InvalidOperationException(
                    $"{type.FullName} has no public constructor Dataverse could use: (string, string), (string) or (). " +
                    "Use the overload that takes a plugin factory.");
            }
            if (unsecure != null || secure != null)
            {
                throw new InvalidOperationException(
                    $"The step has configuration, but {type.FullName} has no public constructor taking (string unsecureConfiguration, " +
                    "string secureConfiguration) or (string unsecureConfiguration), so the plugin could never receive it.");
            }
            return () => Construct<TPlugin>(parameterless);
        }

        // Invokes a plugin constructor, letting an exception it throws surface as itself.
        private static TPlugin Construct<TPlugin>(System.Reflection.ConstructorInfo constructor, params object[] arguments)
        {
            try
            {
                return (TPlugin)constructor.Invoke(arguments);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
