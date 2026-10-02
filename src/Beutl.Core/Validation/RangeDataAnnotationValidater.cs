using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Numerics;

namespace Beutl.Validation;

public sealed class RangeDataAnnotationValidater<TNumber> : RangeValidator<TNumber>
    where TNumber : struct, INumber<TNumber>, IMinMaxValue<TNumber>
{
    public RangeDataAnnotationValidater()
    {
    }

    public RangeDataAnnotationValidater(RangeAttribute attribute)
    {
        Attribute = attribute;
        if (Attribute.OperandType == typeof(double))
        {
            Maximum = TNumber.CreateTruncating((double)attribute.Maximum);
            Minimum = TNumber.CreateTruncating((double)attribute.Minimum);
        }
        else if (Attribute.OperandType == typeof(int))
