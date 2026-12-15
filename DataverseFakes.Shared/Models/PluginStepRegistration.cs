using System.Collections.Generic;

namespace DataverseFakes.Models
{
    /// <summary>
    /// A plugin step for <see cref="XrmFakedContext.RegisterPluginStep{TPlugin}(PluginStepRegistration)"/>, registered
    /// as in Dataverse: message, table, stage, mode, rank, filtering attributes, configuration and images.
    /// </summary>
    public class PluginStepRegistration
    {
        /// <summary>Creates a registration for <paramref name="message"/>.</summary>
        /// <param name="message">The message that triggers the step ("Create", "Update", "Delete"...).</param>
        public PluginStepRegistration(string message)
        {
            Message = message;
        }

        /// <summary>The message that triggers the step.</summary>
        public string Message { get; }

        /// <summary>The step's table. With it and <see cref="PrimaryEntityTypeCode"/> unset, the step runs for every table.</summary>
        public string PrimaryEntityLogicalName { get; set; }

        /// <summary>The step's table by object type code, instead of <see cref="PrimaryEntityLogicalName"/>.</summary>
        public int? PrimaryEntityTypeCode { get; set; }

        /// <summary>The pipeline stage. Defaults to post-operation.</summary>
        public ProcessingStepStage Stage { get; set; } = ProcessingStepStage.Postoperation;

        /// <summary>The execution mode. Defaults to synchronous.</summary>
        public ProcessingStepMode Mode { get; set; } = ProcessingStepMode.Synchronous;

        /// <summary>The execution order among steps of the same message and stage; lower runs first.</summary>
        public int Rank { get; set; } = 1;

        /// <summary>When set, the step only runs when the target contains at least one of these attributes.</summary>
        public string[] FilteringAttributes { get; set; }

        /// <summary>
        /// The unsecure configuration, passed as in Dataverse to the plugin's (string unsecure, string secure) or
        /// (string unsecure) constructor.
        /// </summary>
        public string UnsecureConfiguration { get; set; }

        /// <summary>The step's secure configuration, passed to the plugin's two-string constructor.</summary>
        public string SecureConfiguration { get; set; }

        /// <summary>
        /// The step's images. With any, the plugin gets exactly these, by name and limited to their attributes;
        /// with none, the defaults "PreImage" / "PostImage" with every attribute.
        /// </summary>
        public IList<PluginStepImage> Images { get; } = new List<PluginStepImage>();
    }

    /// <summary>The kind of entity image registered on a plugin step.</summary>
    public enum PluginStepImageType
    {
        /// <summary>The record before the operation.</summary>
        PreImage = 0,

        /// <summary>The record after the operation (post-operation stage only).</summary>
        PostImage = 1,

        /// <summary>Both a pre-image and a post-image under the same name.</summary>
        Both = 2
    }

    /// <summary>An entity image registered on a plugin step.</summary>
    public class PluginStepImage
    {
        /// <summary>Creates an image registration.</summary>
        /// <param name="name">The name (entity alias) the plugin reads the image by.</param>
        /// <param name="imageType">Whether it is a pre-image, a post-image or both.</param>
        /// <param name="attributes">The attributes to include; none means every attribute.</param>
        public PluginStepImage(string name, PluginStepImageType imageType, params string[] attributes)
        {
            Name = name;
            ImageType = imageType;
            Attributes = attributes ?? new string[0];
        }

        /// <summary>The name (entity alias) the plugin reads the image by.</summary>
        public string Name { get; }

        /// <summary>Whether it is a pre-image, a post-image or both.</summary>
        public PluginStepImageType ImageType { get; }

        /// <summary>The attributes included in the image; empty means every attribute.</summary>
        public string[] Attributes { get; }
    }
}
