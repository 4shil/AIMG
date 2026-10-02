using System.ComponentModel.DataAnnotations;
using Beutl.Validation;

namespace Beutl;

// Beutl.Engine adds CreateAnimatable through EnginePropertyExtensions.
public static class Property
{
    public static IExpressionProperty<T> CreateExpression<T>(
        T defaultValue = default(T)!,
        IValidator<T>? validator = null)
    {
        var property = new SimpleProperty<T>(defaultValue, validator);

        return property;
    }

    public static IExpressionProperty<T> CreateExpression<T>(
        T defaultValue,
        params ValidationAttribute[] validationAttributes)
    {
        var validator = validationAttributes.Length > 0
