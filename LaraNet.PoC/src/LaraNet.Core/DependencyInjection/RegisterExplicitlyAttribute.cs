namespace LaraNet.Core.DependencyInjection;

/// <summary>
/// Keeps <c>GeneratedRouteRegistry.RegisterControllers</c> from registering this route model binder or resource policy
/// by convention. Use it when you register the class yourself, for example to choose between two implementations
/// of the same binder or policy, or to register it only in some environments.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class RegisterExplicitlyAttribute : Attribute;
