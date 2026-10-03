using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Numerics;

namespace Beutl.Validation;

public sealed class TupleRangeDataAnnotationValidater<TTuple, TNumber> : RangeValidator<TTuple>
    where TTuple : struct, ITupleConvertible<TTuple, TNumber>
    where TNumber : unmanaged, INumber<TNumber>
{
    public TupleRangeDataAnnotationValidater(RangeAttribute attribute)
    {
        if (attribute.MaximumIsExclusive || attribute.MinimumIsExclusive)
            throw new NotSupportedException("'MaximumIsExclusive' or 'MinimumIsExclusive' cannot be set to True.");

        Attribute = attribute;
        if (Attribute.OperandType == typeof(TTuple)
            && Attribute.Maximum is string maximumStr
