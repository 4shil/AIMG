using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Validation;

namespace Beutl;

internal static class PropertyValidators
{
    public static IValidator<T>[] FromAttributes<T>(IEnumerable<ValidationAttribute> attributes)
    {
        return attributes
            .Select(ConvertValidator<T>)
            .ToArray();
    }

    private static IValidator<T> ConvertValidator<T>(ValidationAttribute att)
    {
        switch (att)
        {
