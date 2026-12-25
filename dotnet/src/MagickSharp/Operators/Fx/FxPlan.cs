namespace MagickSharp.Operators.Fx;

internal enum FxNodeKind : byte { Constant, X, Y, Load, LoadIntensity, Sample, SampleIntensity, Pure, Hsl, Luma, Select }

/// <summary>
/// A value of the data-flow graph. <see cref="A"/> to <see cref="C"/> are other nodes: arguments, coordinates of a sample,
/// or condition and choices of a select. Loads read the pixel at an offset of (Dx, Dy) from the current one.
/// </summary>
internal readonly record struct FxNode(FxNodeKind Kind, FxOp Op = FxOp.Null, int A = -1, int B = -1, int C = -1, double Value = 0,
    int Image = 0, int Channel = 0, bool Weighted = false, int Dx = 0, int Dy = 0);

/// <summary>
/// An expression as a graph of values, shared between the channels, that can be computed a column of pixels at a time. Both
/// sides of a condition are computed and one is selected. Only expressions without loops, random numbers, computed image
/// numbers or symbols that carry over between pixels qualify.
/// </summary>
internal sealed class FxPlan
{
    private const int MaxNodes = 4096;

    private readonly FxExpression _expression;
    private readonly List<FxNode> _nodes = [];
    private readonly Dictionary<FxNode, int> _known = [];

    private FxPlan(FxExpression expression) => _expression = expression;

    /// <summary>In an order where arguments come first.</summary>
    public FxNode[] Nodes { get; private set; } = [];

    /// <summary>The result per channel of the image, or -1.</summary>
    public int[] Outputs { get; } = [-1, -1, -1, -1, -1];

    /// <summary>Whether a node has one value for a whole row.</summary>
    public bool[] Uniform { get; private set; } = [];

    /// <summary>Column storage per node; -1 for uniform nodes.</summary>
    public int[] Registers { get; private set; } = [];
    public int RegisterCount { get; private set; }

    /// <summary>For the first of the loads or samples at one place, all of them; they are computed together.</summary>
    public int[]?[] Groups { get; private set; } = [];

    /// <summary>State while following the elements: node numbers, -1 for "unknown".</summary>
    private sealed class State(int symbols)
    {
        public List<int> Stack = [];
        public int[] Symbols = [.. Enumerable.Repeat(-1, symbols)];
        public int Accumulator = -1;

        public State Copy() => new(0) { Stack = [.. Stack], Symbols = [.. Symbols], Accumulator = Accumulator };
    }

    /// <summary>Returns null when the expression has to run pixel by pixel.</summary>
    public static FxPlan? TryCreate(FxExpression expression, bool[] update)
    {
        FxPlan plan = new(expression);
        Image image = expression.Images[expression.ImageIndex];
        for (int c = 0; c < image.Channels; c++)
        {
            if (!update[c]) continue;
            State state = new(expression.SymbolCount);
            if (!plan.Follow(0, expression.Elements.Length, state, c == image.AlphaIndex ? FxChannel.Alpha : c)) return null;
            if (state.Stack.Count > 1) return null;
            int result = state.Stack.Count == 1 ? state.Stack[0] : state.Accumulator;
            if (result < 0) return null;
            plan.Outputs[c] = result;
        }
        plan.Allocate();
        return plan;
    }

    private int Node(FxNode node)
    {
        if (_known.TryGetValue(node, out int i)) return i;
        _known.Add(node, i = _nodes.Count);
        _nodes.Add(node);
        return i;
    }

    private int Constant(double value) => Node(new(FxNodeKind.Constant, Value: value));
    private bool IsConstant(int node, out double value)
    {
        FxNode n = _nodes[node];
        value = n.Value;
        return n.Kind == FxNodeKind.Constant;
    }

    /// <summary>Symbolically runs elements [from, to). False when that is not possible.</summary>
    private bool Follow(int from, int to, State s, int channel)
    {
        ReadOnlySpan<FxElement> elements = _expression.Elements;
        int current = _expression.ImageIndex;
        Span<int> args = stackalloc int[5];
        for (int i = from; i < to; i++)
        {
            ref readonly FxElement e = ref elements[i];
            if (_nodes.Count > MaxNodes || s.Stack.Count < e.Arguments) return false;
            for (int k = e.Arguments - 1; k >= 0; k--)
            {
                args[k] = s.Stack[^1];
                s.Stack.RemoveAt(s.Stack.Count - 1);
                if (args[k] < 0) return false;
            }
            if (e.Arguments > 0) s.Accumulator = args[0];
            int result;
            switch (e.Op)
            {
                case FxOp.Null: result = Constant(e.Color is null ? e.Value : e.Color[channel < e.Color.Length ? channel : 0]); break;
                case FxOp.IfZeroGoto:
                {
                    // Forward branch over "then", which ends in a jump over "else".
                    int other = e.Index, join;
                    if (other <= i + 1 || other > to || elements[other - 1].Op != FxOp.Goto) return false;
                    join = elements[other - 1].Index;
                    if (join < other || join > to) return false;
                    if (IsConstant(args[0], out double fixedValue))
                    {
                        bool ok = Math.Abs(fixedValue) < Quantum.Epsilon ? Follow(other, join, s, channel) : Follow(i + 1, other - 1, s, channel);
                        if (!ok) return false;
                    }
                    else
                    {
                        State otherwise = s.Copy();
                        if (!Follow(i + 1, other - 1, s, channel) || !Follow(other, join, otherwise, channel)
                            || s.Stack.Count != otherwise.Stack.Count) return false;
                        for (int k = 0; k < s.Stack.Count; k++) s.Stack[k] = Select(args[0], s.Stack[k], otherwise.Stack[k]);
                        for (int k = 0; k < s.Symbols.Length; k++) s.Symbols[k] = Select(args[0], s.Symbols[k], otherwise.Symbols[k]);
                        s.Accumulator = Select(args[0], s.Accumulator, otherwise.Accumulator);
                    }
                    i = join - 1;
                    continue;
                }
                case FxOp.ClearStack:
                    s.Stack.Clear();
                    continue;
                case FxOp.CopyFrom:
                    result = s.Symbols[e.Index];
                    if (result < 0) return false;
                    break;
                case FxOp.CopyTo: result = s.Symbols[e.Index] = args[0]; break;
                case <= FxOp.SubSub:
                {
                    int old = s.Symbols[e.Index];
                    if (old < 0) return false;
                    int value = e.Op switch
                    {
                        FxOp.AddEq => Pure(FxOp.Add, old, args[0]),
                        FxOp.SubtractEq => Pure(FxOp.Subtract, old, args[0]),
                        FxOp.MultiplyEq => Pure(FxOp.Multiply, old, args[0]),
                        FxOp.DivideEq => Pure(FxOp.Divide, old, args[0]),
                        FxOp.PlusPlus => Pure(FxOp.Add, old, Constant(1.0)),
                        _ => Pure(FxOp.Subtract, old, Constant(1.0)),
                    };
                    if (value < 0) return false;
                    s.Symbols[e.Index] = value;
                    result = e.Op is FxOp.PlusPlus or FxOp.SubSub ? old : value;
                    break;
                }
                case FxOp.CoordI: result = Node(new(FxNodeKind.X)); break;
                case FxOp.CoordJ: result = Node(new(FxNodeKind.Y)); break;
                case FxOp.Red or FxOp.Cyan: result = Component(current, 0); break;
                case FxOp.Green or FxOp.Magenta: result = Component(current, 1); break;
                case FxOp.Blue or FxOp.Yellow: result = Component(current, 2); break;
                case FxOp.Black: result = Component(current, 3); break;
                case FxOp.Alpha or FxOp.Opacity: result = Component(current, FxChannel.Alpha); break;
                case FxOp.Luma or FxOp.Luminance:
                    result = Node(new(FxNodeKind.Luma, A: Component(current, 0), B: Component(current, 1), C: Component(current, 2)));
                    break;
                case FxOp.Hue: result = Hsl(current, FxChannel.Hue); break;
                case FxOp.Saturation: result = Hsl(current, FxChannel.Saturation); break;
                case FxOp.Lightness: result = Hsl(current, FxChannel.Lightness); break;
                case FxOp.Intensity: result = IntensityAt(current); break;
                case FxOp.Channel: result = channel < 5 ? args[channel] : Constant(0.0); break;
                case FxOp.U or FxOp.U0 or FxOp.V or FxOp.S: result = Reference(e, e.Op == FxOp.U ? args[0] : -1, channel); break;
                case FxOp.P or FxOp.SP: result = Position(e, current, channel, args[0], args[1]); break;
                case FxOp.VP: result = Position(e, 1, channel, args[0], args[1]); break;
                case FxOp.UP:
                {
                    int number = ImageNumber(args[0]);
                    result = number < 0 ? -1 : Position(e, number, channel, args[1], args[2]);
                    break;
                }
                default:
                    if (FxTables.IsAttribute(e.Op))
                        result = Constant(_expression.Attribute(e.Op, current, FxExpression.AttributeChannel(e.Channel, channel)));
                    else if (FxArithmetic.IsPure(e.Op)) result = Pure(e.Op, args[0], e.Arguments == 2 ? args[1] : -1);
                    else return false;
                    break;
            }
            if (result < 0) return false;
            s.Accumulator = result;
            if (e.Push) s.Stack.Add(result);
        }
        return true;
    }

    private int Select(int condition, int a, int b)
        => a == b ? a : a < 0 || b < 0 ? -1 : Node(new(FxNodeKind.Select, A: condition, B: a, C: b));

    private int Pure(FxOp op, int a, int b)
    {
        double y = 0;
        bool second = b < 0 || IsConstant(b, out y);
        if (op is FxOp.Modulus or FxOp.ShiftLeft or FxOp.ShiftRight or FxOp.Divide)
        {
            // These can fail. A failure in the branch not taken must not count, so only a safe second argument is accepted;
            // division is checked while computing.
            if (!second && op != FxOp.Divide) return -1;
            if (second && op is FxOp.Modulus && Math.Abs(Math.Floor(y + 0.5)) < Quantum.Epsilon) return -1;
            if (second && op is FxOp.Divide && Math.Abs(y) < Quantum.Epsilon) return -1;
            if (second && op is FxOp.ShiftLeft or FxOp.ShiftRight && y is < -0.5 or >= 63.5) return -1;
        }
        if (second && IsConstant(a, out double x)) return Constant(FxArithmetic.Evaluate(op, x, y));
        if (op == FxOp.UnaryPlus) return a;
        if (op is FxOp.Pow or FxOp.Power && second && y == 2.0) return Pure(FxOp.Multiply, a, a);
        return Node(new(FxNodeKind.Pure, op, a, b));
    }

    /// <summary>GetPixelRed() and so on: a missing black or alpha has its default.</summary>
    private int Component(int image, int channel)
        => FxExpression.HasChannel(_expression.Images[image], channel) ? Load(image, channel)
            : Constant(channel == FxChannel.Alpha ? 1.0 : 0.0);

    private int Load(int image, int channel)
        => Node(new(FxNodeKind.Load, Image: image, Channel: FxExpression.Offset(_expression.Images[image], channel)));

    private int Hsl(int image, int component)
        => Node(new(FxNodeKind.Hsl, A: Load(image, 0), B: Load(image, 1), C: Load(image, 2), Channel: component));

    private int IntensityAt(int image) => IsWholeSimple(_expression.Images[image]) ? Node(new(FxNodeKind.LoadIntensity, Image: image)) : -1;

    /// <summary>
    /// Whether interpolation at a whole position involves only that pixel. Not so when the image interpolates over an area.
    /// </summary>
    private static bool IsWholeSimple(Image image) => image.Attributes.Interpolate is InterpolateMethod.Undefined
        or InterpolateMethod.Bilinear;

    private int ImageNumber(int node)
    {
        int count = _expression.Images.Length;
        if (!IsConstant(node, out double value)) return -1;
        double i = Math.Floor(value + 0.5);
        if (i < 0) i += count;
        return i >= 0 && i < count ? (int)i : -1;
    }

    private int Reference(in FxElement e, int number, int channel)
    {
        int image = e.Op switch { FxOp.U => ImageNumber(number), FxOp.U0 => 0, FxOp.V => 1, _ => _expression.ImageIndex };
        if (image < 0) return -1;
        if (e.Attribute != FxOp.AttributeEnd)
            return Constant(_expression.Attribute(e.Attribute, image, FxExpression.AttributeChannel(e.Channel, channel)));
        if (e.Channel == FxChannel.Intensity) return IntensityAt(image);
        return FxChannel.IsHsl(e.Channel) ? Hsl(image, e.Channel) : Load(image, FxExpression.PixelChannel(e.Channel, channel));
    }

    private int Position(in FxElement e, int image, int channel, int x, int y)
    {
        if (!FxChannel.IsHsl(e.Channel))
            return Position(e.Relative, image, e.Channel == FxChannel.Intensity ? FxChannel.Intensity
                : FxExpression.PixelChannel(e.Channel, channel), x, y);
        int r = Position(e.Relative, image, 0, x, y), g = Position(e.Relative, image, 1, x, y), b = Position(e.Relative, image, 2, x, y);
        return r < 0 || g < 0 || b < 0 ? -1 : Node(new(FxNodeKind.Hsl, A: r, B: g, C: b, Channel: e.Channel));
    }

    private int Position(bool relative, int number, int channel, int x, int y)
    {
        Image image = _expression.Images[number];
        bool intensity = channel == FxChannel.Intensity;
        if (!intensity && !FxExpression.HasChannel(image, channel)) return Constant(channel == FxChannel.Alpha ? 1.0 : 0.0);
        bool weighted = !intensity && FxExpression.IsWeighted(image, channel);
        int offset = intensity ? 0 : FxExpression.Offset(image, channel);
        if (relative && IsConstant(x, out double dx) && IsConstant(y, out double dy) && dx == Math.Floor(dx) && dy == Math.Floor(dy)
            && Math.Abs(dx) < 1 << 24 && Math.Abs(dy) < 1 << 24 && IsWholeSimple(image))
            return Node(new(intensity ? FxNodeKind.LoadIntensity : FxNodeKind.Load, Image: number, Channel: offset, Weighted: weighted,
                Dx: (int)dx, Dy: (int)dy));
        if (relative)
        {
            x = Pure(FxOp.Add, Node(new(FxNodeKind.X)), x);
            y = Pure(FxOp.Add, Node(new(FxNodeKind.Y)), y);
        }
        return Node(new(intensity ? FxNodeKind.SampleIntensity : FxNodeKind.Sample, A: x, B: y, Image: number, Channel: offset,
            Weighted: weighted));
    }

    /// <summary>Drops unused nodes, groups loads and assigns columns, reusing them once their value is no longer needed.</summary>
    private void Allocate()
    {
        Nodes = [.. _nodes];
        int n = Nodes.Length;
        int[] last = new int[n];
        Array.Fill(last, -1);
        foreach (int o in Outputs) if (o >= 0) last[o] = n;
        for (int i = n - 1; i >= 0; i--)
        {
            if (last[i] < 0) continue;
            FxNode node = Nodes[i];
            foreach (int a in (ReadOnlySpan<int>)[node.A, node.B, node.C]) if (a >= 0) last[a] = Math.Max(last[a], i);
        }
        Uniform = new bool[n];
        Registers = new int[n];
        Array.Fill(Registers, -1);
        Groups = new int[]?[n];
        Stack<int> free = new();
        int[] remainingUntil = last;
        Dictionary<FxNode, List<int>> places = [];
        for (int i = 0; i < n; i++)
        {
            if (last[i] < 0 || Nodes[i].Kind is not (FxNodeKind.Load or FxNodeKind.Sample)) continue;
            FxNode place = Nodes[i] with { Channel = 0, Weighted = false };
            if (!places.TryGetValue(place, out List<int>? members)) places.Add(place, members = []);
            members.Add(i);
        }
        foreach (List<int> members in places.Values) Groups[members[0]] = [.. members];
        for (int i = 0; i < n; i++)
        {
            if (last[i] < 0) continue;
            FxNode node = Nodes[i];
            Uniform[i] = node.Kind switch
            {
                FxNodeKind.Constant or FxNodeKind.Y => true,
                FxNodeKind.Pure or FxNodeKind.Select => Uniform[node.A] && (node.B < 0 || Uniform[node.B]) && (node.C < 0 || Uniform[node.C]),
                _ => false,
            };
            if (!Uniform[i])
            {
                foreach (int m in Groups[i] ?? [i])
                    if (Registers[m] < 0) Registers[m] = free.TryPop(out int r) ? r : RegisterCount++;
            }
            for (int a = 0; a <= i; a++)
                if (remainingUntil[a] == i && Registers[a] >= 0) free.Push(Registers[a]);
        }
    }

    /// <summary>Whether a node is needed.</summary>
    public bool IsUsed(int node) => Uniform[node] || Registers[node] >= 0;
}
