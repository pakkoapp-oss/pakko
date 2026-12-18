namespace Archiver.Core.Recovery;

/// <summary>How many slice-sized inputs a combination reads and outputs it writes.</summary>
internal readonly record struct Par2CombineShape(long SliceSize, int InputCount, int OutputCount);

/// <summary>
/// output o = Σ_i coefficient(o, i) · input i, every input and output one slice long (T-F275).
/// Creating recovery data is this with the inputs the file's slices; repairing is this with the
/// inputs the intact slices plus the chosen recovery blocks. Memory stays bounded whatever the
/// slice size: the slice is processed in ranges, each range reading only its part of every input.
/// T-F607: the next batch is read while the current one is computed, into a second set of input
/// buffers, so a disk read no longer stops every core.
/// </summary>
internal static class Par2SliceCombiner
{
    private const long OutputBudget = 256L << 20;
    private const int MaxRangeWidth = 16 << 20;
    private const long InputBatchBudget = 64L << 20;
    private const int MaxBatch = 64;
    private const int ChunkWidth = 64 << 10;

    /// <summary>T-F623: the most the buffers take, whatever the file and the cores: the outputs and
    /// two batches of inputs (the factors are a few KiB). The set is written after the writer ends,
    /// so this is never beside a writer's workers.</summary>
    internal const long MostBufferBytes = OutputBudget + 2 * InputBatchBudget;

    /// <summary>Fills <paramref name="buffer"/> with input <paramref name="input"/>'s bytes at
    /// <paramref name="offsetInSlice"/>, zero past its end.</summary>
    internal delegate void InputReader(int input, long offsetInSlice, Span<byte> buffer);

    internal delegate void OutputWriter(int output, long offsetInSlice, ReadOnlySpan<byte> data);

    /// <summary>Runs the whole combination; <paramref name="progress"/> gets the input bytes each
    /// step consumed, InputCount · SliceSize in all. <paramref name="maxRangeWidth"/> lets a test
    /// force many ranges on small slices.</summary>
    internal static void Combine(Par2CombineShape shape, Func<int, int, ushort> coefficient,
        InputReader read, OutputWriter write, Action<long>? progress, CancellationToken cancellationToken, int maxRangeWidth = MaxRangeWidth)
    {
        int width = RangeWidth(Math.Min(shape.SliceSize, maxRangeWidth), shape.OutputCount);
        int batch = (int)Math.Clamp(InputBatchBudget / width, 1, MaxBatch);
        int inputs = Math.Min(batch, shape.InputCount);
        byte[][][] inputSets = [NewBuffers(inputs, width), NewBuffers(inputs, width)];
        var buffers = new Buffers(NewBuffers(shape.OutputCount, width), inputSets[0], new ushort[shape.OutputCount * batch]);
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Step[] steps = Steps(shape, width, batch);

        Task? pending = null;
        try
        {
            pending = ReadAsync(steps[0], inputSets[0], read, cancellationToken);
            for (int s = 0; s < steps.Length; s++)
            {
                Step step = steps[s];
                pending?.GetAwaiter().GetResult();
                pending = s + 1 < steps.Length ? ReadAsync(steps[s + 1], inputSets[(s + 1) % 2], read, cancellationToken) : null;
                if (step.First == 0)
                {
                    foreach (byte[] output in buffers.Outputs)
                        Array.Clear(output);
                }

                FillFactors(buffers.Factors, batch, step.First, step.Count, coefficient);
                ApplyBatch(buffers with { Inputs = inputSets[s % 2] }, batch, step.Count, step.Width, options);
                progress?.Invoke((long)step.Count * step.Width);

                if (step.First + step.Count >= shape.InputCount)
                {
                    for (int o = 0; o < shape.OutputCount; o++)
                        write(o, step.Start, buffers.Outputs[o].AsSpan(0, step.Width));
                }
            }
        }
        finally
        {
            WaitQuietly(pending);
        }
    }

    /// <summary>One batch of inputs over one range: what is read, then combined.</summary>
    private readonly record struct Step(long Start, int Width, int First, int Count);

    private static Step[] Steps(Par2CombineShape shape, int width, int batch)
    {
        var steps = new List<Step>();
        for (long start = 0; start < shape.SliceSize; start += width)
        {
            int rangeWidth = (int)Math.Min(width, shape.SliceSize - start);
            for (int first = 0; first < shape.InputCount; first += batch)
                steps.Add(new Step(start, rangeWidth, first, Math.Min(batch, shape.InputCount - first)));
        }
        return [.. steps];
    }

    private static Task ReadAsync(Step step, byte[][] inputs, InputReader read, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            for (int g = 0; g < step.Count; g++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                read(step.First + g, step.Start, inputs[g].AsSpan(0, step.Width));
            }
        }, cancellationToken);

    // A step that failed or was cancelled leaves the next read running: it must end before the
    // caller closes the files it reads.
    private static void WaitQuietly(Task? pending)
    {
        if (pending is null)
            return;
        try
        {
            pending.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // the step's own exception, already in flight, says why
        }
    }

    // factors[o * batch + g] = the coefficient of input first + g in output o.
    private static void FillFactors(ushort[] factors, int batch, int first, int count, Func<int, int, ushort> coefficient)
    {
        for (int o = 0; o < factors.Length / batch; o++)
        {
            for (int g = 0; g < count; g++)
                factors[o * batch + g] = coefficient(o, first + g);
        }
    }

    // Every output chunk gets the batch's inputs, chunks and outputs in parallel.
    private static void ApplyBatch(Buffers buffers, int batch, int count, int rangeWidth, ParallelOptions options)
    {
        int chunks = (rangeWidth + ChunkWidth - 1) / ChunkWidth;
        Parallel.For(0, buffers.Outputs.Length * chunks, options, task =>
        {
            int o = task / chunks;
            int from = task % chunks * ChunkWidth;
            int length = Math.Min(ChunkWidth, rangeWidth - from);
            Span<byte> destination = buffers.Outputs[o].AsSpan(from, length);
            for (int g = 0; g < count; g++)
                Gf16Region.MulAdd(buffers.Factors[o * batch + g], buffers.Inputs[g].AsSpan(from, length), destination);
        });
    }

    private sealed record Buffers(byte[][] Outputs, byte[][] Inputs, ushort[] Factors);

    /// <summary>The range of each slice one step processes: all outputs together fit the budget.
    /// A multiple of 4, as slice sizes are.</summary>
    internal static int RangeWidth(long sliceSize, int outputCount)
    {
        long width = Math.Min(Math.Min(sliceSize, MaxRangeWidth), OutputBudget / Math.Max(outputCount, 1));
        return (int)Math.Max(4, width & ~3L);
    }

    private static byte[][] NewBuffers(int count, int length)
    {
        byte[][] buffers = new byte[count][];
        for (int i = 0; i < count; i++)
            buffers[i] = new byte[length];
        return buffers;
    }
}
