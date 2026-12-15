using CacheOrchestrator.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace CacheOrchestrator.OutputCache;

/// <summary>
/// MVC application model convention that turns <see cref="CacheDomainAttribute"/> into a
/// <see cref="DomainOutputCachePolicy"/> filter on each matching action.
/// </summary>
/// <remarks>
/// Action-level attributes override controller-level attributes. Registered automatically by
/// <c>AddCacheOrchestrator</c>. MVC retains identity attributes but does not invoke
/// their metadata providers, so bind them while the action model is being built.
/// </remarks>
internal sealed class CacheDomainConvention : IApplicationModelConvention
{
    /// <summary>
    /// Scans controllers and actions and attaches <see cref="DomainOutputCachePolicy"/> where a domain is declared.
    /// </summary>
    /// <param name="application">The MVC application model to update.</param>
    public void Apply(ApplicationModel application)
    {
        foreach (ControllerModel controller in application.Controllers)
        {
            CacheDomainAttribute? controllerAttr = controller.Attributes
                .OfType<CacheDomainAttribute>()
                .LastOrDefault();

            foreach (ActionModel action in controller.Actions)
            {
                CacheDomainAttribute? actionAttr = action.Attributes
                    .OfType<CacheDomainAttribute>()
                    .LastOrDefault()
                    ?? controllerAttr;

                if (actionAttr is not null)
                    action.Filters.Add(EndpointConventionBuilderExtensions.CreatePolicy(actionAttr));

                BindIdentity(controller, action);
            }
        }
    }

    private static void BindIdentity(ControllerModel controller, ActionModel action)
    {
        CacheIdentityEndpointMetadata? metadata = null;
        foreach (object attribute in controller.Attributes.Concat(action.Attributes))
        {
            if (attribute is CacheIdentityAttribute named)
                Add(named.Methods, CacheIdentityBinding.CreateNamed(named.ContractName));
            else if (attribute is ContentHashCacheIdentityAttribute hash)
                Add(hash.Methods, CacheIdentityBinding.CreateContentHash(hash.MaxBodyBytes));
        }

        if (metadata is not null)
        {
            foreach (SelectorModel selector in action.Selectors)
                selector.EndpointMetadata.Add(metadata);
        }

        void Add(string[] methods, CacheIdentityBinding binding)
        {
            metadata ??= new CacheIdentityEndpointMetadata();
            foreach (string method in CacheIdentityEndpointExtensions.NormalizeMethods(methods))
                metadata.AddBinding(method, binding, action.DisplayName);
        }
    }
}
