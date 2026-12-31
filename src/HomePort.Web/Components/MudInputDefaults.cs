using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace HomePort.Web.Components;

/// <summary>
/// Creates the UI's components (in place of the framework's activator) and gives every MudBlazor text field, numeric
/// field, select, autocomplete and picker the admin form look before its parameters are set: outlined and dense. So
/// all forms match without each page saying so, and a page that passes its own <c>Variant</c> or <c>Margin</c> still
/// gets it. MudBlazor 9 has no global input defaults of its own. It also names the loading bars ("Loading") for screen
/// readers, unless a page gives one an <c>aria-label</c> of its own.
/// </summary>
internal sealed class MudInputDefaults(IServiceProvider services) : IComponentActivator
{
    public const Variant InputVariant = Variant.Outlined;
    public const Margin InputMargin = Margin.Dense;

    private static readonly ConcurrentDictionary<Type, ObjectFactory> Factories = new();
    private static readonly ConcurrentDictionary<Type, Action<IComponent>?> Defaults = new();

    public IComponent CreateInstance(Type componentType)
    {
        if (!typeof(IComponent).IsAssignableFrom(componentType))
        {
            throw new ArgumentException($"{componentType.FullName} is not a component.", nameof(componentType));
        }

        // ActivatorUtilities, like the framework's own activator, so components with constructor injection still work.
        var factory = Factories.GetOrAdd(componentType, type => ActivatorUtilities.CreateFactory(type, Type.EmptyTypes));
        var component = (IComponent)factory(services, null);
        Defaults.GetOrAdd(componentType, FindDefaults)?.Invoke(component);
        return component;
    }

    private static Action<IComponent>? FindDefaults(Type type)
    {
        if (type == typeof(MudProgressLinear))
        {
            // A dictionary each: it belongs to the component. Attributes written on the page replace it as a whole.
            var attributes = type.GetProperty(nameof(MudProgressLinear.UserAttributes))!;
            return component => attributes.SetValue(component, new Dictionary<string, object?> { ["aria-label"] = "Loading" });
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType &&
                (current.GetGenericTypeDefinition() == typeof(MudBaseInput<>) || current.GetGenericTypeDefinition() == typeof(MudPicker<>)))
            {
                var variant = current.GetProperty(nameof(MudBaseInput<string>.Variant))!;
                var margin = current.GetProperty(nameof(MudBaseInput<string>.Margin))!;
                return component =>
                {
                    variant.SetValue(component, InputVariant);
                    margin.SetValue(component, InputMargin);
                };
            }
        }

        return null;
    }
}
