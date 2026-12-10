namespace KScript.Runtime
{
    internal sealed partial class FastBlocks
    {
        // Evaluate a pure integer expression across a batch of range values. Each operation then runs in
        // a straight loop, with its operands and operation selected once for the batch. No machine-code emitter
        // is needed on platforms where Native.RunLoop cannot run.
        private const int SumBatch = 128;

        private static int SumRange(NumberSetStep add, Cell[] slots, int counter, double first, double every, int total)
        {
            if (total < SumBatch || add.Code != 1 || add.Only < 0 || add.Only == counter) return 0;
            // Whole 32-bit endpoints and stride make first + i * every exact throughout this range.
            double last = first + (total - 1) * every;
            if (first != (int)first || every != (int)every || last != (int)last) return 0;
            ref Cell accumulator = ref slots[add.Only];
            double start = accumulator.O == Number ? accumulator.D : accumulator.O is double d ? d : double.NaN;
            // Adding a negative zero to a negative zero must keep the sign.
            if (start != (long)start || start == 0 && double.IsNegative(start)) return 0;
            double largest = IntegerBound(add.Value, counter, Math.Max(Math.Abs(first), Math.Abs(last)), 0);
            if (!(Math.Abs(start) + total * largest < WholeNumbers.SafeLimit)) return 0;

            Span<long> terms = stackalloc long[SumBatch];
            long sum = (long)start, stride = (long)every;
            ref Cell index = ref slots[counter];
            index.O = Number;
            for (int i = 0; i < total;)
            {
                long from = (long)first + i * stride;
                index.D = first + i * every;
                int count = CountTurns(add.Interpreter, add.Module, add.Element, Math.Min(terms.Length, total - i));
                Span<long> batch = terms[..count];
                IntegerValues(add.Value, batch, from, stride);
                foreach (long term in batch) sum += term;
                accumulator.O = Number;
                accumulator.D = sum;
                i += count;
                index.D = first + (i - 1) * every;
            }
            return total;
        }

        // A finite bound proves every intermediate result is an integer in the range where double
        // arithmetic is exact. In particular, check a remainder's input before reducing its bound.
        private static double IntegerBound(NumberNode node, int counter, double largestIndex, int depth)
        {
            // IntegerValues keeps one batch on the stack for each nested binary operation.
            if (depth == 8) return double.PositiveInfinity;
            if (node is SlotNumber slot && slot.Slot == counter) return largestIndex;
            if (node is ConstantNumber c && c.Value == (long)c.Value && Math.Abs(c.Value) < WholeNumbers.SafeLimit) return Math.Abs(c.Value);
            if (node is RemainderByNumber rem)
            {
                double input = IntegerBound(rem.left.Node, counter, largestIndex, depth + 1);
                return double.IsFinite(input) ? Math.Min(input, Math.Abs(rem.By) - 1) : double.PositiveInfinity;
            }
            var (op, left, right) = IntegerBinary(node);
            if (op == 0) return double.PositiveInfinity;
            double a = IntegerBound(left, counter, largestIndex, depth + 1);
            double b = IntegerBound(right, counter, largestIndex, depth + 1);
            double result = op == 3 ? a * b : a + b;
            return result < WholeNumbers.SafeLimit ? result : double.PositiveInfinity;
        }

        private static (int Op, NumberNode Left, NumberNode Right) IntegerBinary(NumberNode node) => node switch
        {
            AddNumber n => (1, n.left.Node, n.right.Node),
            SubtractNumber n => (2, n.left.Node, n.right.Node),
            MultiplyNumber n => (3, n.left.Node, n.right.Node),
            _ => default,
        };

        private static void IntegerValues(NumberNode node, Span<long> output, long first, long stride)
        {
            switch (node)
            {
                case SlotNumber:
                    for (int i = 0; i < output.Length; i++, first += stride) output[i] = first;
                    return;
                case ConstantNumber c:
                    output.Fill((long)c.Value);
                    return;
                case RemainderByNumber rem:
                    IntegerValues(rem.left.Node, output, first, stride);
                    long divisor = rem.By;
                    for (int i = 0; i < output.Length; i++) output[i] %= divisor;
                    return;
            }
            var (op, left, right) = IntegerBinary(node);
            Span<long> other = stackalloc long[output.Length];
            IntegerValues(left, output, first, stride);
            IntegerValues(right, other, first, stride);
            switch (op)
            {
                case 1:
                    for (int i = 0; i < output.Length; i++) output[i] += other[i];
                    break;
                case 2:
                    for (int i = 0; i < output.Length; i++) output[i] -= other[i];
                    break;
                case 3:
                    for (int i = 0; i < output.Length; i++) output[i] *= other[i];
                    break;
            }
        }
    }
}
