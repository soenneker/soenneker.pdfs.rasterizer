namespace Soenneker.Pdfs.Rasterizer;

internal readonly record struct CalculatorInstruction(CalculatorOp Op, double Operand = 0);
