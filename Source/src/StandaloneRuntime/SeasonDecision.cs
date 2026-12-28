namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum SeasonChoice { None, Advance, Save, Leave }

    internal sealed class SeasonDecision
    {
        internal bool Confirming { get; private set; }
        internal int Selection { get; private set; }
        private readonly bool host;
        internal int Count => Confirming ? 2 : host ? 3 : 1;

        internal SeasonDecision(bool host) { this.host=host; }
        internal void Move(int direction) => Selection=(Selection+direction+Count)%Count;

        internal void Back()
        {
            Confirming=!Confirming;
            Selection=0;
        }

        internal SeasonChoice Choose(int index)
        {
            if (index<0 || index>=Count) return SeasonChoice.None;
            if (Confirming)
            {
                if (index==1) return SeasonChoice.Leave;
                Back();
            }
            else if (host && index<2) return index==0 ? SeasonChoice.Advance : SeasonChoice.Save;
            else Back();
            return SeasonChoice.None;
        }
    }
}
