using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfCalculator
{
    private static readonly FrozenDictionary<string, CalculatorOp> Operators = Enum.GetValues<CalculatorOp>()
        .Where(static op => op >= CalculatorOp.Abs)
        .ToFrozenDictionary(static op => op.ToString().ToLowerInvariant(), StringComparer.Ordinal);

    private readonly CalculatorInstruction[] _instructions;
    private readonly PdfParseBudget _budget;

    internal PdfCalculator(byte[] bytes, PdfParseBudget budget)
    {
        _budget = budget;
        if (bytes.Length > 65536) throw new InvalidDataException("Calculator program exceeds size limit.");
        var instructions = new List<CalculatorInstruction>();
        int cursor = 0;
        string Next()
        {
            while (cursor < bytes.Length)
            {
                byte c = bytes[cursor];
                if (c == '%') { while (cursor < bytes.Length && bytes[cursor] is not (10 or 13)) cursor++; continue; }
                if (White(c)) { cursor++; continue; }
                int start = cursor++;
                if (c is not (123 or 125))
                    while (cursor < bytes.Length && !White(bytes[cursor]) && bytes[cursor] is not (37 or 123 or 125)) cursor++;
                return Encoding.ASCII.GetString(bytes, start, cursor - start);
            }
            return "";
        }
        static bool White(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
        void Block(int depth)
        {
            if (depth > 32) throw new InvalidDataException("Calculator nesting exceeds limit.");
            while (true)
            {
                var token = Next();
                if (token == "}") return;
                if (instructions.Count >= 4096) throw new InvalidDataException("Calculator instruction limit exceeded.");
                budget.Value();
                if (token == "{")
                {
                    int branch = instructions.Count;
                    instructions.Add(default);
                    Block(depth + 1);
                    string control = Next();
                    if (control == "{")
                    {
                        int jump = instructions.Count;
                        instructions.Add(default);
                        instructions[branch] = new(CalculatorOp.BranchFalse, instructions.Count);
                        Block(depth + 1);
                        if (Next() != "ifelse") throw new InvalidDataException("Expected calculator ifelse.");
                        instructions[jump] = new(CalculatorOp.Jump, instructions.Count);
                    }
                    else if (control == "if") instructions[branch] = new(CalculatorOp.BranchFalse, instructions.Count);
                    else throw new InvalidDataException("Expected calculator conditional.");
                }
                else if (int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int integer))
                    instructions.Add(new(CalculatorOp.Integer, integer));
                else if (double.TryParse(token, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                             CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
                    instructions.Add(new(CalculatorOp.Real, number));
                else if (Operators.TryGetValue(token, out var op)) instructions.Add(new(op));
                else throw new InvalidDataException("Invalid calculator instruction.");
            }
        }
        if (Next() != "{") throw new InvalidDataException("Expected calculator procedure.");
        Block(0);
        if (Next().Length != 0) throw new InvalidDataException("Trailing calculator tokens.");
        _instructions = instructions.ToArray();
    }

    internal void Evaluate(double input, Span<double> output)
    {
        Span<CalculatorValue> stack = stackalloc CalculatorValue[100];
        stack[0] = CalculatorValue.Real(input);
        int n=Execute(stack,1);
        if (n < output.Length) throw StackError();
        for (int i = 0; i < output.Length; i++) output[i] = stack[n - output.Length + i].Number;
    }

    internal int Execute(Span<CalculatorValue> stack,int n)
    {
        _budget.Scan(_instructions.Length);
        for (int pc = 0; pc < _instructions.Length;)
        {
            var (op, operand) = _instructions[pc++];
            if (op == CalculatorOp.Jump) { pc = (int)operand; continue; }
            if (op is CalculatorOp.Integer or CalculatorOp.Real or CalculatorOp.True or CalculatorOp.False or CalculatorOp.Dup)
            {
                if (n == stack.Length || (n == 0 && op == CalculatorOp.Dup)) throw StackError();
                stack[n] = op switch
                {
                    CalculatorOp.Integer => CalculatorValue.Integer((int)operand),
                    CalculatorOp.Real => CalculatorValue.Real(operand),
                    CalculatorOp.Dup => stack[n - 1],
                    _ => CalculatorValue.Boolean(op == CalculatorOp.True)
                };
                n++;
                continue;
            }
            if (n == 0) throw StackError();
            var b = stack[--n];
            switch (op)
            {
                case CalculatorOp.BranchFalse: if (!b.Bool) pc = (int)operand; continue;
                case CalculatorOp.Pop: continue;
                case CalculatorOp.Index:
                    int at = b.Int;
                    if ((uint)at >= n) throw StackError();
                    stack[n] = stack[n - 1 - at]; n++; continue;
                case CalculatorOp.Copy:
                    int count = b.Int;
                    if ((uint)count > n || count > stack.Length - n) throw StackError();
                    stack.Slice(n - count, count).CopyTo(stack[n..]); n += count; continue;
                case CalculatorOp.Not: stack[n++] = b.IsBoolean ? CalculatorValue.Boolean(!b.Bool) : CalculatorValue.Integer(~b.Int); continue;
                case CalculatorOp.Abs: stack[n++] = b.NumericResult(Math.Abs(b.Number)); continue;
                case CalculatorOp.Neg: stack[n++] = b.NumericResult(-b.Number); continue;
                case CalculatorOp.Ceiling: stack[n++] = b.NumericResult(Math.Ceiling(b.Number)); continue;
                case CalculatorOp.Floor: stack[n++] = b.NumericResult(Math.Floor(b.Number)); continue;
                case CalculatorOp.Round: stack[n++] = b.NumericResult(Math.Floor(b.Number + .5)); continue;
                case CalculatorOp.Truncate: stack[n++] = b.NumericResult(Math.Truncate(b.Number)); continue;
                case CalculatorOp.Cvi: stack[n++] = CalculatorValue.Integer(checked((int)b.Number)); continue;
                case CalculatorOp.Cvr: stack[n++] = CalculatorValue.Real(b.Number); continue;
                case CalculatorOp.Sin: stack[n++] = CalculatorValue.Real(Math.Sin(b.Number * Math.PI / 180)); continue;
                case CalculatorOp.Cos: stack[n++] = CalculatorValue.Real(Math.Cos(b.Number * Math.PI / 180)); continue;
                case CalculatorOp.Sqrt: stack[n++] = CalculatorValue.Real(Math.Sqrt(b.Number)); continue;
                case CalculatorOp.Ln: stack[n++] = CalculatorValue.Real(Math.Log(b.Number)); continue;
                case CalculatorOp.Log: stack[n++] = CalculatorValue.Real(Math.Log10(b.Number)); continue;
            }
            if (n == 0) throw StackError();
            var a = stack[--n];
            switch (op)
            {
                case CalculatorOp.Exch: stack[n++] = b; stack[n++] = a; continue;
                case CalculatorOp.Roll:
                    int size = a.Int, shift = b.Int;
                    if ((uint)size > n) throw StackError();
                    if (size > 1)
                    {
                        shift %= size;
                        if (shift < 0) shift += size;
                        var slice = stack.Slice(n - size, size);
                        slice.Reverse(); slice[..shift].Reverse(); slice[shift..].Reverse();
                    }
                    continue;
                case CalculatorOp.And: case CalculatorOp.Or: case CalculatorOp.Xor:
                    stack[n++] = a.IsBoolean ? CalculatorValue.Boolean(op switch
                    {
                        CalculatorOp.And => a.Bool & b.Bool, CalculatorOp.Or => a.Bool | b.Bool, _ => a.Bool ^ b.Bool
                    }) : CalculatorValue.Integer(op switch
                    {
                        CalculatorOp.And => a.Int & b.Int, CalculatorOp.Or => a.Int | b.Int, _ => a.Int ^ b.Int
                    });
                    continue;
                case CalculatorOp.Bitshift:
                    int bits = a.Int, distance = b.Int;
                    stack[n++] = CalculatorValue.Integer(distance is >= 32 or <= -32 ? 0 :
                        distance >= 0 ? bits << distance : bits >>> -distance); continue;
                case CalculatorOp.Eq: case CalculatorOp.Ne:
                    bool equal = a.IsBoolean == b.IsBoolean && (a.IsBoolean ? a.Bool == b.Bool : a.Number == b.Number);
                    stack[n++] = CalculatorValue.Boolean(op == CalculatorOp.Eq ? equal : !equal); continue;
                case CalculatorOp.Ge: case CalculatorOp.Gt: case CalculatorOp.Le: case CalculatorOp.Lt:
                    stack[n++] = CalculatorValue.Boolean(op switch
                    {
                        CalculatorOp.Ge => a.Number >= b.Number, CalculatorOp.Gt => a.Number > b.Number,
                        CalculatorOp.Le => a.Number <= b.Number, _ => a.Number < b.Number
                    }); continue;
                case CalculatorOp.Idiv: case CalculatorOp.Mod:
                    long dividend = a.Int, divisor = b.Int;
                    if (divisor == 0) throw new InvalidDataException("Calculator integer division by zero.");
                    stack[n++] = CalculatorValue.Integer(checked((int)(op == CalculatorOp.Mod ? dividend % divisor : dividend / divisor))); continue;
            }
            double x = a.Number, y = b.Number;
            double result = op switch
            {
                CalculatorOp.Add => x + y, CalculatorOp.Sub => x - y, CalculatorOp.Mul => x * y,
                CalculatorOp.Div => x / y, CalculatorOp.Exp => Math.Pow(x, y),
                CalculatorOp.Atan when x != 0 || y != 0 => (Math.Atan2(x, y) * 180 / Math.PI + 360) % 360,
                _ => throw new InvalidDataException("Invalid calculator arithmetic.")
            };
            stack[n++] = a.IsInteger && b.IsInteger && op is (CalculatorOp.Add or CalculatorOp.Sub or CalculatorOp.Mul)
                ? a.NumericResult(result) : CalculatorValue.Real(result);
        }
        return n;
    }

    private static InvalidDataException StackError() => new("Invalid calculator operand stack.");
}
