namespace MagickSharp;

/// <summary>
/// Least-squares fits through the normal equations: LeastSquaresAddTerms() and GaussJordanElimination() from
/// MagickCore/matrix.c. The original eliminates in 80-bit arithmetic; a pair of doubles is at least as precise.
/// </summary>
internal sealed class LeastSquares(int terms, int results)
{
    private readonly double[] _matrix = new double[terms * terms];
    private readonly double[] _vectors = new double[results * terms];

    /// <summary>Adds one sample: the terms of the equation and the value wanted for each result.</summary>
    public void Add(ReadOnlySpan<double> term, ReadOnlySpan<double> result)
    {
        for (int j = 0; j < terms; j++)
        {
            for (int i = 0; i < terms; i++)
                _matrix[i * terms + j] = Math.FusedMultiplyAdd(term[i], term[j], _matrix[i * terms + j]);
            for (int i = 0; i < results; i++)
                _vectors[i * terms + j] = Math.FusedMultiplyAdd(result[i], term[j], _vectors[i * terms + j]);
        }
    }

    /// <summary>The coefficients of each result in turn, or null when the samples do not determine them.</summary>
    public double[]? Solve()
    {
        const double tiny = 3.3621e-300;
        Pair[] m = Array.ConvertAll(_matrix, x => new Pair(x, 0));
        Span<bool> done = stackalloc bool[terms];
        done.Clear();
        for (int i = 0; i < terms; i++)
        {
            double max = 0;
            int row = -1, column = -1;
            for (int j = 0; j < terms; j++)
                if (!done[j])
                    for (int k = 0; k < terms; k++)
                        if (!done[k] && Math.Abs(m[j * terms + k].High) > max)
                            (max, row, column) = (Math.Abs(m[j * terms + k].High), j, k);
            if (column < 0 || max < tiny) return null;
            done[column] = true;
            if (row != column)
            {
                for (int k = 0; k < terms; k++) (m[row * terms + k], m[column * terms + k]) = (m[column * terms + k], m[row * terms + k]);
                for (int k = 0; k < results; k++)
                    (_vectors[k * terms + row], _vectors[k * terms + column]) = (_vectors[k * terms + column], _vectors[k * terms + row]);
            }
            Pair scale = Pair.Reciprocal(m[column * terms + column]);
            m[column * terms + column] = new(1, 0);
            for (int j = 0; j < terms; j++) m[column * terms + j] *= scale;
            for (int j = 0; j < results; j++) _vectors[j * terms + column] *= scale.High;
            for (int j = 0; j < terms; j++)
            {
                if (j == column) continue;
                scale = m[j * terms + column];
                m[j * terms + column] = default;
                for (int k = 0; k < terms; k++) m[j * terms + k] -= scale * m[column * terms + k];
                for (int k = 0; k < results; k++)
                    _vectors[k * terms + j] -= (scale * new Pair(_vectors[k * terms + column], 0)).High;
            }
        }
        return _vectors;
    }

    /// <summary>An unevaluated sum of two doubles.</summary>
    private readonly record struct Pair(double High, double Low)
    {
        public static Pair operator *(Pair a, Pair b)
        {
            double p = a.High * b.High;
            double e = Math.FusedMultiplyAdd(a.High, b.High, -p) + (a.High * b.Low + a.Low * b.High);
            return Normalize(p, e);
        }

        public static Pair operator -(Pair a, Pair b)
        {
            double s = a.High - b.High, v = s - a.High;
            double e = a.High - (s - v) - (b.High + v) + (a.Low - b.Low);
            return Normalize(s, e);
        }

        public static Pair Reciprocal(Pair a)
        {
            double q = 1.0 / a.High;
            Pair rest = new Pair(1, 0) - a * new Pair(q, 0);
            return Normalize(q, rest.High / a.High);
        }

        private static Pair Normalize(double high, double low)
        {
            double s = high + low;
            return new(s, low - (s - high));
        }
    }
}
