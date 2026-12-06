using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct CalculatorValue
{
    private readonly double _value;
    private readonly CalculatorOp _type;
    private CalculatorValue(double value, CalculatorOp type) => (_value, _type) = (value, type);
    internal static CalculatorValue Integer(int value) => new(value, CalculatorOp.Integer);
    internal static CalculatorValue Real(double value) => double.IsFinite(value)
        ? new(value, CalculatorOp.Real) : throw new InvalidDataException("Invalid calculator arithmetic.");
    internal static CalculatorValue Boolean(bool value) => new(value ? 1 : 0, CalculatorOp.True);
    internal bool IsInteger => _type == CalculatorOp.Integer;
    internal bool IsBoolean => _type == CalculatorOp.True;
    internal int Int => IsInteger ? (int)_value : throw new InvalidDataException("Expected calculator integer.");
    internal bool Bool => IsBoolean ? _value != 0 : throw new InvalidDataException("Expected calculator boolean.");
    internal double Number => IsBoolean ? throw new InvalidDataException("Expected calculator number.") : _value;
    internal CalculatorValue NumericResult(double value) =>
        IsInteger && value >= int.MinValue && value <= int.MaxValue ? Integer((int)value) : Real(value);
}
