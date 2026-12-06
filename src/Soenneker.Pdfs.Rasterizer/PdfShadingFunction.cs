using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfShadingFunction(Func<object, byte[]> readStream)
{
    private int _functionCount;

    internal PdfColorFunction Parse(PdfDocument doc, object reference, int channels)
    {
        object functions = doc.Resolve(reference);
        if (functions is List<object> list)
        {
            if (list.Count != channels) throw new InvalidDataException("Invalid shading function count.");
            var transforms = list.Select(f => Function(doc, f, 1, 0)).ToArray();
            return (t, output) => { for (int i = 0; i < channels; i++) transforms[i](t, output.Slice(i, 1)); };
        }
        return Function(doc, reference, channels, 0);
    }

    internal PdfVectorFunction ParseVector(PdfDocument doc,object reference,int inputs,int channels,int depth=0)
    {
        if (depth>=8 || inputs is <1 or >32 || channels is <1 or >32) throw new InvalidDataException("Invalid vector function dimensions or nesting.");
        if (inputs==1)
        {
            var scalar=Parse(doc,reference,channels);
            return (input,output)=>scalar(input[0],output);
        }
        if (doc.Resolve(reference) is List<object> list)
        {
            if (list.Count!=channels) throw new InvalidDataException("Invalid function array size.");
            var transforms=list.Select(f=>ParseVector(doc,f,inputs,1,depth+1)).ToArray();
            return (input,output)=>
            {
                for (int i=0;i<transforms.Length;i++) transforms[i](input,output.Slice(i,1));
            };
        }
        var data=doc.Dictionary(reference);
        var domain=Numbers(doc,data["/Domain"],2*inputs);
        var range=Numbers(doc,data["/Range"],2*channels);
        int type=checked((int)doc.Number(data["/FunctionType"]));
        for (int i=0;i<inputs;i++)
            if (domain[2*i]>=domain[2*i+1]) throw new InvalidDataException("Invalid function domain.");
        if (type==4)
        {
            var calculator=new PdfCalculator(readStream(reference),doc.Budget);
            return (input,output)=>
            {
                Span<CalculatorValue> stack=stackalloc CalculatorValue[100];
                for (int i=0;i<inputs;i++) stack[i]=CalculatorValue.Real(Math.Clamp(input[i],domain[2*i],domain[2*i+1]));
                int n=calculator.Execute(stack,inputs);
                if (n<channels) throw new InvalidDataException("Missing function results.");
                for (int i=0;i<channels;i++) output[i]=Math.Clamp(stack[n-channels+i].Number,range[2*i],range[2*i+1]);
            };
        }
        if (type!=0) throw new InvalidDataException("Expected a sampled or calculator function for multiple inputs.");
        var size=Numbers(doc,data["/Size"],inputs);
        var strides=new long[inputs];
        var encode=new double[2*inputs];
        long samples=channels;
        for (int i=0;i<inputs;i++)
        {
            if (size[i]<1 || size[i]!=Math.Truncate(size[i])) throw new InvalidDataException("Invalid sample dimensions.");
            encode[2*i+1]=size[i]-1;
            strides[i]=samples;
            samples=checked(samples*(int)size[i]);
        }
        if (data.TryGetValue("/Encode",out var encoded)) encode=Numbers(doc,encoded,inputs*2);
        var decode=data.TryGetValue("/Decode",out var decoded)?Numbers(doc,decoded,channels*2):range;
        int bits=checked((int)doc.Number(data["/BitsPerSample"]));
        if (bits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32)) throw new InvalidDataException("Invalid sample precision.");
        float order=data.TryGetValue("/Order",out var interpolation)?doc.Number(interpolation):1;
        if (order is not (1 or 3)) throw new InvalidDataException("Invalid sample interpolation order.");
        var bytes=readStream(reference);
        if (checked(samples*bits+7)/8!=bytes.Length) throw new InvalidDataException("Invalid sample table length.");
        double divisor=(1UL<<bits)-1;
        return (input,output)=>
        {
            Span<double> weights=stackalloc double[inputs*4];
            Span<long> offsets=stackalloc long[inputs*4];
            Span<int> counts=stackalloc int[inputs];
            int combinations=1;
            for (int axis=0;axis<inputs;axis++)
            {
                double unit=(Math.Clamp(input[axis],domain[2*axis],domain[2*axis+1])-domain[2*axis])/(domain[2*axis+1]-domain[2*axis]);
                double position=Math.Clamp(encode[2*axis]+unit*(encode[2*axis+1]-encode[2*axis]),0,size[axis]-1);
                int low=(int)position;
                double t=position-low;
                int first=low,k=axis*4,count=1;
                if (t==0) weights[k]=1;
                else if (order==3 && size[axis]>=4)
                {
                    count=4;first--;
                    weights[k]=-.5*t*(1-t)*(1-t);
                    weights[k+1]=1+t*t*(-2.5+1.5*t);
                    weights[k+2]=t*(.5+t*(2-1.5*t));
                    weights[k+3]=-.5*t*t*(1-t);
                }
                else {count=2;weights[k]=1-t;weights[k+1]=t;}
                counts[axis]=count;
                combinations=checked(combinations*count);
                for (int j=0;j<count;j++) offsets[k+j]=strides[axis]*Math.Clamp(first+j,0,(int)size[axis]-1);
            }
            doc.Budget.Scan(checked(combinations*channels*inputs));
            output[..channels].Clear();
            for (int index=0;index<combinations;index++)
            {
                if ((index & 4095) == 0) doc.Budget.Cancellation.ThrowIfCancellationRequested();
                int n=index;
                double weight=1;
                long offset=0;
                for (int axis=0;axis<inputs;axis++)
                {
                    int which=axis*4+n%counts[axis];n/=counts[axis];
                    weight*=weights[which];offset+=offsets[which];
                }
                for (int c=0;c<channels;c++)
                {
                    uint sample = ReadSample(bytes, offset + c, bits);
                    output[c] += weight * sample / divisor;
                }
            }
            for (int i=0;i<channels;i++) output[i]=Math.Clamp(decode[2*i]+output[i]*(decode[2*i+1]-decode[2*i]),range[2*i],range[2*i+1]);
        };
    }

    private static uint ReadSample(byte[] bytes, long index, int bits)
    {
        long bitOffset = index * bits;
        int pos = (int)(bitOffset >> 3);
        return bits switch
        {
            8 => bytes[pos],
            16 => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos)),
            32 => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos)),
            24 => (uint)(bytes[pos] << 16 | bytes[pos + 1] << 8 | bytes[pos + 2]),
            12 => (uint)(BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos)) >> ((index & 1) == 0 ? 4 : 0)) & 4095,
            _ => (uint)(bytes[pos] >> (8 - bits - (int)(bitOffset & 7))) & ((1u << bits) - 1)
        };
    }

    internal static double[] Numbers(PdfDocument doc, object value, int length)
    {
        var values = doc.ArrayValue(value);
        if (values.Count != length) throw new InvalidDataException("Invalid shading parameter count.");
        return values.Select(n => (double)doc.Number(n)).ToArray();
    }

    private PdfColorFunction Function(PdfDocument doc, object reference, int channels, int depth)
    {
        if (depth > 8 || ++_functionCount > 512) throw new InvalidDataException("Shading function nesting limit exceeded.");
        var data = doc.Dictionary(reference);
        double[] domain = Numbers(doc, data["/Domain"], 2);
        if (domain[0] >= domain[1]) throw new InvalidDataException("Invalid function domain.");
        double[]? range = data.TryGetValue("/Range", out var bounds) ? Numbers(doc, bounds, 2 * channels) : null;
        PdfColorFunction evaluate;
        switch (doc.Number(data["/FunctionType"]))
        {
            case 0:
                if (range == null) throw new InvalidDataException("Missing sampled function range.");
                int size = checked((int)Numbers(doc, data["/Size"], 1)[0]);
                int bits = checked((int)doc.Number(data["/BitsPerSample"]));
                if (size < 1 || bits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32))
                    throw new InvalidDataException("Invalid sampled function dimensions.");
                float order = data.TryGetValue("/Order", out var interpolation) ? doc.Number(interpolation) : 1;
                if (order is not (1 or 3)) throw new InvalidDataException("Invalid sampled function interpolation.");
                var encoded = data.TryGetValue("/Encode", out var enc) ? Numbers(doc, enc, 2) : [0, size - 1d];
                var decoded = data.TryGetValue("/Decode", out var dec) ? Numbers(doc, dec, channels * 2) : range;
                var samples = readStream(reference);
                if (((long)size * channels * bits + 7) / 8 != samples.Length) throw new InvalidDataException("Invalid sampled function stream length.");
                double Sample(int index, int component)
                {
                    return ReadSample(samples, (long)index * channels + component, bits) / (double)((1UL << bits) - 1);
                }
                double[]? table = null;
                if ((long)size * channels <= 1024)
                {
                    table = new double[size * channels];
                    for (int j = 0; j < table.Length; j++) table[j] = Sample(j / channels, j % channels);
                }
                evaluate = (x, result) =>
                {
                    double position = Math.Clamp(encoded[0] + (x - domain[0]) / (domain[1] - domain[0]) * (encoded[1] - encoded[0]), 0, size - 1);
                    int left = (int)position, right = Math.Min(left + 1, size - 1);
                    double fraction = position - left;
                    for (int i = 0; i < channels; i++)
                    {
                        double a = table == null ? Sample(left, i) : table[left * channels + i];
                        double b = table == null ? Sample(right, i) : table[right * channels + i];
                        double value = a * (1 - fraction) + b * fraction;
                        if (order == 3 && size >= 4)
                        {
                            int before = Math.Max(0, left - 1), after = Math.Min(size - 1, right + 1);
                            double p = table == null ? Sample(before, i) : table[before * channels + i];
                            double q = table == null ? Sample(after, i) : table[after * channels + i];
                            value = a + .5 * fraction * (b - p + fraction * (2*p - 5*a + 4*b - q +
                                fraction * (3*a - 3*b + q - p)));
                        }
                        result[i] = decoded[2*i] + value * (decoded[2*i+1] - decoded[2*i]);
                    }
                };
                break;
            case 2:
                var c0 = data.TryGetValue("/C0", out var a) ? Numbers(doc, a, channels) : channels == 1 ? [0d] : throw new InvalidDataException("Missing shading endpoints.");
                var c1 = data.TryGetValue("/C1", out var b) ? Numbers(doc, b, channels) : channels == 1 ? [1d] : throw new InvalidDataException("Missing shading endpoints.");
                double exponent = doc.Number(data["/N"]);
                evaluate = (x, result) =>
                {
                    double p = exponent == 1 ? x : Math.Pow(x, exponent);
                    if (!double.IsFinite(p)) throw new InvalidDataException("Invalid exponential shading function.");
                    for (int i = 0; i < channels; i++) result[i] = c0[i] + p * (c1[i] - c0[i]);
                };
                break;
            case 3:
                var parts = doc.ArrayValue(data["/Functions"]);
                if (parts.Count is < 1 or > 256) throw new InvalidDataException("Invalid stitching function count.");
                var functions = parts.Select(p => Function(doc, p, channels, depth + 1)).ToArray();
                var splits = Numbers(doc, data["/Bounds"], parts.Count - 1);
                var encode = Numbers(doc, data["/Encode"], 2 * parts.Count);
                double previous = domain[0];
                foreach (double split in splits)
                {
                    if (split <= previous || split >= domain[1]) throw new InvalidDataException("Invalid shading bounds.");
                    previous = split;
                }
                evaluate = (x, result) =>
                {
                    int index = Array.BinarySearch(splits, x);
                    index = index >= 0 ? index + 1 : ~index;
                    double lo = index == 0 ? domain[0] : splits[index - 1], hi = index == splits.Length ? domain[1] : splits[index];
                    double u = (x - lo) / (hi - lo);
                    functions[index](encode[2 * index] * (1 - u) + encode[2 * index + 1] * u, result);
                };
                break;
            case 4:
                if (range == null) throw new InvalidDataException("Missing calculator function range.");
                evaluate = new PdfCalculator(readStream(reference), doc.Budget).Evaluate;
                break;
            default: throw new NotSupportedException("Unsupported PDF shading function.");
        }
        return (x, result) =>
        {
            evaluate(Math.Clamp(x, domain[0], domain[1]), result);
            if (range != null)
                for (int i = 0; i < channels; i++) result[i] = Math.Clamp(result[i], range[2 * i], range[2 * i + 1]);
        };
    }

    internal static int Color(ReadOnlySpan<double> values,PdfRgbProfile? profile=null)
    {
        int color = 0;
        foreach (double v in values) color = (color << 8) + (int)Math.Floor(Math.Clamp(v, 0, 1) * 255 + .5);
        if (profile!=null) return profile.Convert(values.Length==1?color*0x010101:color);
        return values.Length switch
        {
            1=>color*0x010101, 4=>DeviceCmyk.ToRgb((int)((uint)color>>24),(color>>16)&255,(color>>8)&255,color&255), _=>color
        };
    }

}
