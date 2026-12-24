using Aspire.Hosting.ApplicationModel;

namespace Gloaming.Samples.Wholesale.Orchestration;

internal static class PinnedImageExtensions
{
    // The image is one name:tag@sha256:digest literal, as in the tests, so that Renovate moves
    // every copy together. The resource keeps Aspire's repository and takes the tag and digest.
    public static IResourceBuilder<T> WithPinnedImage<T>(
        this IResourceBuilder<T> resource,
        string image
    )
        where T : ContainerResource
    {
        string[] parts = image.Split(':', '@');
        return resource.WithImageTag(parts[1]).WithImageSHA256(parts[3]);
    }
}
