using System.Numerics;

namespace AL_FluidContinuity;

// One native collision-detection interval. Indices are solver slots, not emitter ordinals.
internal sealed class TrailStep
{
    internal struct Particle
    {
        internal Vector3 Start, End;
        internal float Smoothing, ContactTime;
        internal int Phase, Filter;
        internal bool Attached;
    }

    internal delegate bool Deposit(int particle, int anchor, float time, Vector3 position, out Vector3 attachedEnd);
    // anchor == -1 means use this particle's original native contact.
    internal const int OriginalContact = -1;
    private enum Kind
    {
        Enter,
        FirstContact,
        Exit
    }

    private readonly record struct Boundary(double Time, Kind Kind, int Group, int Anchor, int Particle);
    private readonly List<Boundary> events = new();
    private readonly Dictionary<(int group, int anchor), int> occupants = new();
    private readonly List<(int a, int b)> links = new();
    private readonly List<int> anchors = new(), minXOrder = new();
    internal readonly List<int> Active = new();
    internal Particle[] Particles = Array.Empty<Particle>();
    private int[] parent = Array.Empty<int>();
    private bool[] present = Array.Empty<bool>(), touching = Array.Empty<bool>();

    internal void Reset(int capacity)
    {
        foreach (int id in Active)
        {
            present[id] = false;
            if (id < memberships.Length)
                memberships[id]?.Clear();
        }

        Active.Clear();
        anchors.Clear();
        minXOrder.Clear();
        links.Clear();
        events.Clear();
        occupants.Clear();
        if (capacity <= parent.Length)
            return;
        Array.Resize(ref Particles, capacity);
        Array.Resize(ref parent, capacity);
        Array.Resize(ref present, capacity);
        Array.Resize(ref touching, capacity);
    }

    internal void Add(int id, Particle p)
    {
        present[id] = true;
        Particles[id] = p;
        Active.Add(id);
        if (p.Attached)
            anchors.Add(id);
        else
            minXOrder.Add(id);
    }

    internal bool Contains(int id) => (uint)id < present.Length && present[id];
    internal void Remove(int id)
    {
        present[id] = false;
        Active.Remove(id);
        if (Particles[id].Attached) anchors.Remove(id);
        else minXOrder.Remove(id);
    }
    internal bool AllAttached => anchors.Count == Active.Count;
    internal bool HasAnchors => anchors.Count != 0;

    internal void NativePair(int a, int b)
    {
        if (Contains(a) && Contains(b) && !(Particles[a].Attached && Particles[b].Attached))
            links.Add((a, b));
    }

    private int Root(int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    private void Groups()
    {
        foreach (int id in Active)
        {
            parent[id] = id;
            touching[id] = false;
        }

        foreach (var(a, b)in links)
        {
            ref var p = ref Particles[a];
            ref var q = ref Particles[b];
            if (p.Attached || q.Attached)
                continue;
            float r = Math.Max(p.Smoothing, q.Smoothing);
            // The Burst pair list also contains speculative pairs out to R + collisionMargin.
            // The two density kernels have no support beyond max(hA, hB).
            var distance = p.Start - q.Start;
            if (distance.LengthSquared() <= r * r)
                parent[Root(b)] = Root(a);
        }
    }

    // Time interval, within one sampled step, for which |P(t) - A(t)| <= r.
    // Both objects may move. A particle that only grazes the sphere never occupies it.
    internal static bool Interval(Vector3 from, Vector3 to, float r, out double enter, out double exit)
    {
        enter = 0;
        exit = double.PositiveInfinity;
        double x = from.X, y = from.Y, z = from.Z;
        double dx = (double)to.X - x, dy = (double)to.Y - y, dz = (double)to.Z - z;
        double aa = dx * dx + dy * dy + dz * dz;
        double c = x * x + y * y + z * z - (double)r * r;
        if (aa == 0)
            return c <= 0;
        double b = x * dx + y * dy + z * dz;
        double disc = b * b - aa * c;
        if (disc <= 0)
            return false;
        double root = Math.Sqrt(disc);
        double near = (-b - root) / aa, far = (-b + root) / aa;
        if (far < 0 || near > 1)
            return false;
        enter = Math.Max(0, near);
        // Exactly on the boundary at t=1 is still inside. Outward movement in the
        // next interval generates the exit at its t=0, including a boundary start.
        if (far < 1)
            exit = Math.Max(0, far);
        return true;
    }

    private static bool CanInteract(in Particle p, in Particle a)
    {
        const int group = 0xffffff, selfCollide = 1 << 24;
        if ((p.Phase & group) == (a.Phase & group))
            return (p.Phase & a.Phase & selfCollide) != 0;
        return FiltersMatch(p.Filter, a.Filter);
    }

    internal static bool FiltersMatch(int a, int b) => (((uint)a >> 16) & (uint)b & 0xffff) != 0 && (((uint)b >> 16) & (uint)a & 0xffff) != 0;
    private float MinX(int id) => Math.Min(Particles[id].Start.X, Particles[id].End.X);
    private float MaxX(int id) => Math.Max(Particles[id].Start.X, Particles[id].End.X);
    private void AddRangeEvents(float fraction)
    {
        if (anchors.Count == 0 || minXOrder.Count == 0)
            return;
        // Sweep the two sets of swept bounds. A fast crossing can occur even if Obi
        // had no pair for these two at the previous collision-detection sample.
        float maxR = 0;
        foreach (int id in Active)
            maxR = Math.Max(maxR, Particles[id].Smoothing);
        float reach = maxR * fraction;
        anchors.Sort((a, b) => MinX(a).CompareTo(MinX(b)));
        minXOrder.Sort((a, b) => MinX(a).CompareTo(MinX(b)));
        int first = 0;
        foreach (int a in anchors)
        {
            ref var anchor = ref Particles[a];
            float left = MinX(a) - reach, right = MaxX(a) + reach;
            while (first < minXOrder.Count && MaxX(minXOrder[first]) < left)
                first++;
            for (int j = first; j < minXOrder.Count; j++)
            {
                int p = minXOrder[j];
                if (MinX(p) > right)
                    break;
                ref var particle = ref Particles[p];
                if (MaxX(p) < left || !CanInteract(particle, anchor))
                    continue;
                float r = fraction * Math.Max(particle.Smoothing, anchor.Smoothing);
                if (!Interval(particle.Start - anchor.Start, particle.End - anchor.End, r, out double enter, out double exit))
                    continue;
                int group = Root(p);
                events.Add(new(enter, Kind.Enter, group, a, p));
                if (exit < double.PositiveInfinity)
                    events.Add(new(exit, Kind.Exit, group, a, p));
            }
        }
    }

    internal void Solve(float fraction, Deposit deposit)
    {
        if (AllAttached)
            return;
        Groups();
        foreach (int p in minXOrder)
        {
            if (float.IsFinite(Particles[p].ContactTime))
                events.Add(new(Particles[p].ContactTime, Kind.FirstContact, Root(p), OriginalContact, p));
        }

        AddRangeEvents(fraction);
        events.Sort(static (a, b) =>
        {
            int order = a.Time.CompareTo(b.Time);
            if (order == 0)
                order = a.Kind.CompareTo(b.Kind); // an entry at an exit keeps the range occupied
            if (order == 0)
                order = a.Particle.CompareTo(b.Particle);
            return order == 0 ? a.Anchor.CompareTo(b.Anchor) : order;
        });
        foreach (var e in events)
        {
            var key = (e.Group, e.Anchor);
            ref var p = ref Particles[e.Particle];
            if (p.Attached)
                continue;
            if (e.Kind == Kind.Enter)
            {
                occupants[key] = occupants.GetValueOrDefault(key) + 1;
                Membership(e.Particle).Add(key);
                continue;
            }

            if (e.Kind == Kind.Exit)
            {
                Membership(e.Particle).Remove(key);
                if (--occupants[key] != 0)
                    continue;
            }
            else if (e.Kind == Kind.FirstContact && touching[e.Group])
                continue;
            float time = (float)e.Time;
            if (!deposit(e.Particle, e.Anchor, time, Vector3.Lerp(p.Start, p.End, time), out var end))
                continue;
            if (e.Kind == Kind.FirstContact)
                touching[e.Group] = true;
            // Leaving via attachment to another object is not an outward crossing.
            // Remove this particle from other counts without creating synthetic exits.
            foreach (var occupied in Membership(e.Particle))
                --occupants[occupied];
            Membership(e.Particle).Clear();
            p.Attached = true;
            p.End = end;
        }

    }

    private List<(int, int)>[] memberships = Array.Empty<List<(int, int)>>();
    private List<(int, int)> Membership(int p)
    {
        if (memberships.Length < parent.Length)
            Array.Resize(ref memberships, parent.Length);
        return memberships[p] ??= new();
    }

}
