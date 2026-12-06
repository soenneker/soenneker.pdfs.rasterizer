using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Soenneker.Pdfs.Rasterizer;

// ITU-T T.88 Annex E. Each context stores its probability state and most-probable symbol.
internal sealed class MqDecoder
{
    // Table E.1 (Qe, next MPS state, next LPS state, MPS switch flag).
    private static readonly (uint Qe, byte Mps, byte Lps)[] States = BuildStates();

    private static (uint Qe, byte Mps, byte Lps)[] BuildStates()
    {
        ReadOnlySpan<(ushort Qe, byte Mps, byte Lps, byte Swap)> transitions = [
            (0x5601, 1, 1, 1),
            (0x3401, 2, 6, 0),
            (0x1801, 3, 9, 0),
            (0x0AC1, 4, 12, 0),
            (0x0521, 5, 29, 0),
            (0x0221, 38, 33, 0),
            (0x5601, 7, 6, 1),
            (0x5401, 8, 14, 0),
            (0x4801, 9, 14, 0),
            (0x3801, 10, 14, 0),
            (0x3001, 11, 17, 0),
            (0x2401, 12, 18, 0),
            (0x1C01, 13, 20, 0),
            (0x1601, 29, 21, 0),
            (0x5601, 15, 14, 1),
            (0x5401, 16, 14, 0),
            (0x5101, 17, 15, 0),
            (0x4801, 18, 16, 0),
            (0x3801, 19, 17, 0),
            (0x3401, 20, 18, 0),
            (0x3001, 21, 19, 0),
            (0x2801, 22, 19, 0),
            (0x2401, 23, 20, 0),
            (0x2201, 24, 21, 0),
            (0x1C01, 25, 22, 0),
            (0x1801, 26, 23, 0),
            (0x1601, 27, 24, 0),
            (0x1401, 28, 25, 0),
            (0x1201, 29, 26, 0),
            (0x1101, 30, 27, 0),
            (0x0AC1, 31, 28, 0),
            (0x09C1, 32, 29, 0),
            (0x08A1, 33, 30, 0),
            (0x0521, 34, 31, 0),
            (0x0441, 35, 32, 0),
            (0x02A1, 36, 33, 0),
            (0x0221, 37, 34, 0),
            (0x0141, 38, 35, 0),
            (0x0111, 39, 36, 0),
            (0x0085, 40, 37, 0),
            (0x0049, 41, 38, 0),
            (0x0025, 42, 39, 0),
            (0x0015, 43, 40, 0),
            (0x0009, 44, 41, 0),
            (0x0005, 45, 42, 0),
            (0x0001, 45, 43, 0),
            (0x5601, 46, 46, 0)
        ];
        var states = new (uint Qe, byte Mps, byte Lps)[transitions.Length * 2];
        for (int i = 0; i < states.Length; i++)
        {
            var next = transitions[i >> 1];
            int mps = i & 1;
            states[i] = (next.Qe, (byte)(2 * next.Mps + mps), (byte)(2 * next.Lps + (mps ^ next.Swap)));
        }
        return states;
    }

    private readonly ReadOnlyMemory<byte> _input;
    private int _pos, _bits;
    private uint _interval = 0x8000, _code;

    internal MqDecoder(ReadOnlyMemory<byte> input)
    {
        if (input.Length == 0) throw new InvalidDataException("Missing MQ arithmetic data.");
        _input = input;
        _code = (uint)input.Span[0] << 16;
        ByteIn();
        _code <<= 7;
        _bits -= 7;
    }

    private void ByteIn()
    {
        int current = _pos < _input.Length ? _input.Span[_pos] : 255;
        int next = _pos + 1 < _input.Length ? _input.Span[_pos + 1] : 255;
        if (current == 255 && next > 143) { _code += 0xff00; _bits = 8; return; }
        _pos++;
        _bits = current == 255 ? 7 : 8;
        _code += (uint)next << (16 - _bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Bit(ref byte context)
    {
        var state = States[context];
        int mps = context & 1;
        _interval -= state.Qe;
        bool lessProbable;
        if ((_code >> 16) < state.Qe)
        {
            lessProbable = _interval >= state.Qe;
            _interval = state.Qe;
        }
        else
        {
            _code -= state.Qe << 16;
            if (_interval >= 0x8000) return mps;
            lessProbable = _interval < state.Qe;
        }
        int result = lessProbable ? 1 - mps : mps;
        context = lessProbable ? state.Lps : state.Mps;
        do
        {
            if (_bits == 0) ByteIn();
            _interval <<= 1;
            _code <<= 1;
            _bits--;
        } while (_interval < 0x8000);
        return result;
    }
}
