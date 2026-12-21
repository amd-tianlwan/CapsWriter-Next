using System.Numerics;

namespace CapsWriter.Core.Text;

public static class PyMath
{
    /// <summary>
    /// Python's round(x, ndigits) for floats: round-half-even on the exact binary value, then the nearest double.
    /// Math.Round scales by 10^n first, which can land on a false midpoint (1 - 3/80 rounds differently).
    /// </summary>
    public static double Round(double x, int ndigits)
    {
        if (ndigits < 0 || ndigits > 15)
            throw new ArgumentOutOfRangeException(nameof(ndigits));
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0)
            return x;

        long bits = BitConverter.DoubleToInt64Bits(x);
        bool negative = bits < 0;
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (exponent == 0)
            exponent = 1;
        else
            mantissa |= 1L << 52;
        exponent -= 1075;

        BigInteger num = mantissa, den = BigInteger.One;
        if (exponent > 0)
            num <<= exponent;
        else
            den <<= -exponent;
        num *= BigInteger.Pow(10, ndigits);

        var q = BigInteger.DivRem(num, den, out var r);
        var twice = r * 2;
        if (twice > den || (twice == den && !q.IsEven))
            q += 1;

        double result = (double)q / Powers10[ndigits];
        return negative ? -result : result;
    }

    private static readonly double[] Powers10 =
        [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15];
}
