namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // D-GF-136 THE LIFT TOP READBACK'S RESULT, HELD UNTIL THE BAKE TAKES IT (engine-free; FieldChainGpu). An AsyncGPUReadbackRequest's data
    // live only in the frame it completes; a poll in a later frame sees the request disposed and reports an error (the 12-22 failures: the
    // parity scene steps every second frame, the game's feed only when it has budget). So the readback's completion callback stores the
    // two maxima (or the error) here in its own frame, and Step reads them whenever it is next called.
    // GENERATION RULE (as RdfGridGpu.OnFinishedRead): every request gets the generation current when it is made; Start, Clear (a reset
    // bake, a disposed chain) advance it, so a callback of an older request changes nothing.
    internal sealed class LiftTopLatch
    {
        private int generation;

        internal bool Requested { get; private set; }
        internal bool Arrived { get; private set; }
        internal bool Error { get; private set; }
        internal float LiftMaxM { get; private set; }
        internal float SpreadMaxM { get; private set; }

        // a new request: its generation (hand it to the callback)
        internal int Start()
        {
            generation++;
            Requested = true;
            Arrived = Error = false;
            LiftMaxM = SpreadMaxM = 0f;
            return generation;
        }

        // no request outstanding (a bake begun, reset or the chain disposed): any callback still in flight is ignored
        internal void Clear()
        {
            generation++;
            Requested = Arrived = Error = false;
            LiftMaxM = SpreadMaxM = 0f;
        }

        // whether gen is the outstanding request's (the callback reads the data only then)
        internal bool IsCurrent(int gen)
        {
            return Requested && gen == generation;
        }

        // the completion callback of the request of generation gen; false: an older request, ignored
        internal bool Arrive(int gen, bool error, float liftMaxM, float spreadMaxM)
        {
            if (gen != generation || !Requested) return false;
            Arrived = true;
            Error = error;
            LiftMaxM = error ? 0f : liftMaxM;
            SpreadMaxM = error ? 0f : spreadMaxM;
            return true;
        }
    }
}
