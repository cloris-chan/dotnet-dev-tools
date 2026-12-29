using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class Probe
{
    private static readonly ManualResetEventSlim Ready = new(false);
    private static readonly ManualResetEventSlim Finish = new(false);
    private static int sum;
    private static string tag = "";

    private static int Main(string[] args)
    {
        tag = args[1];
        var attr = typeof(Probe).GetMethod(nameof(TaskLeaf), BindingFlags.Static | BindingFlags.NonPublic)!
            .GetCustomAttribute<AsyncStateMachineAttribute>();
        File.WriteAllText(tag + ".start", $"{Environment.ProcessId} {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} stateMachine={attr is not null}");
        var result = args[0] switch
        {
            "parallel" => ParallelCalls(),
            "workers" => Workers(),
            "pause" => PauseProbe(),
            "attach" => AttachProbe(),
            "throw" => CatchAsync().GetAwaiter().GetResult(),
            "condition" => Condition(),
            _ => Extra(args[0])
        };
        File.WriteAllText(tag + ".done", result.ToString());
        return 0;
    }

    private static async Task<int> Pipeline()
    {
        int count = 20;
        int a = await TaskLeaf(count);                  // @taskCall
        int b = await ValueLeaf(a);                     // @valueCall
        await VoidLeaf(b);                              // @voidCall
        int c = await ValueTask.FromResult(b + 1);      // @fast
        return c + sum;                                 // @end
    }

    private static async Task<int> TaskLeaf(int seed)
    {                                                   // @taskBegin
        int n = seed * 2;                               // @taskFirst
        await Task.Yield();                             // @taskAwait
        int answer = n + 1;                             // @taskAfter
        return answer;                                  // @taskReturn
    }

    private static async ValueTask<int> ValueLeaf(int seed)
    {
        int n = seed + 1;
        await Task.Delay(45).ConfigureAwait(false);     // @valueAwait
        int answer = n + 1;                             // @valueAfter
        return answer;                                  // @valueReturn
    }

    private static async ValueTask VoidLeaf(int seed)
    {
        int n = seed + 1;
        await Task.Delay(45).ConfigureAwait(false);     // @voidAwait
        sum = n;                                        // @voidAfter
    }

    private static int ParallelCalls()
    {
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> a = ConcurrentLeaf(1, first.Task);
        Task<int> b = ConcurrentLeaf(2, second.Task);
        second.SetResult(2);
        int right = b.GetAwaiter().GetResult();
        first.SetResult(1);
        int left = a.GetAwaiter().GetResult();
        return left + right;
    }

    private static async Task<int> ConcurrentLeaf(int id, Task<int> gate)
    {
        int stamp = id * 100;
        int offset = await gate;                        // @compete
        int result = stamp + offset;                    // @won
        return result;
    }

    private static int Workers()
    {
        var parked = new Thread(ParkedWorker) { Name = "Probe-parked", IsBackground = true };
        var active = new Thread(ActiveWorker) { Name = "Probe-active", IsBackground = true };
        parked.Start();
        if (!Ready.Wait(20000)) return -1;
        active.Start();
        if (!active.Join(25000) || !parked.Join(25000)) return -2;
        return sum;
    }

    private static void ParkedWorker()
    {
        int token = 701;
        Ready.Set();
        if (!Finish.Wait(30000)) return;                // @parked
        Interlocked.Add(ref sum, token);                // @released
    }

    private static void ActiveWorker()
    {
        int token = 302;
        int amount = token + 1;                         // @active
        Interlocked.Add(ref sum, amount);               // @activeNext
        Finish.Set();
    }

    private static int PauseProbe()
    {
        var t = new Thread(PauseWorker) { Name = "Probe-pause", IsBackground = true };
        t.Start();
        if (!Ready.Wait(20000)) return -3;
        File.WriteAllText(tag + ".ready", "yes");
        WaitForGo();
        Finish.Set();
        if (!t.Join(15000)) return -4;
        return sum;
    }

    private static void PauseWorker()
    {
        Ready.Set();
        while (!Finish.IsSet)
            Thread.Sleep(4);
        sum = 71;
    }

    private static void WaitForGo()
    {
        for (var i = 0; i < 6000; i++)
        {
            if (File.Exists(tag + ".go")) return;
            Thread.Sleep(5);
        }
        throw new TimeoutException();
    }

    private static int AttachProbe()
    {
        File.WriteAllText(tag + ".ready", "yes");
        WaitForGo();
        return AttachLeaf(40);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AttachLeaf(int seed)
    {
        int value = seed + 1;
        return value + 1;                               // @attached
    }

    private static async Task<int> CatchAsync()
    {
        try
        {
            await Task.Yield();
            throw new InvalidOperationException("test-probe"); // @thrown
        }
        catch (InvalidOperationException)
        {
            return 53;
        }
    }

    private static int Condition()
    {
        int total = 0;
        for (int i = 1; i <= 5; i++)
        {
            total += i;                                 // @cond
        }
        return total;
    }

    private static int Extra(string mode) => mode switch
    {
        "source" or "sourceOut" => CustomSource(),
        "yield" => StreamConsumer().GetAwaiter().GetResult(),
        "yieldOrdered" => OrderedStream(),
        "race8" => RaceEight(),
        "frozen" or "free" => ThreadStep(),
        "interrupt" => Interruption(),
        "peek" or "noPeek" => Display(),
        _ => Pipeline().GetAwaiter().GetResult()
    };

    private sealed class Completion : System.Threading.Tasks.Sources.IValueTaskSource<int>
    {
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<int> core;
        public ValueTask<int> Pending => new(this, core.Version);
        public void Signal() => core.SetResult(21);
        public int GetResult(short token) => core.GetResult(token);
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> fn, object? state, short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => core.OnCompleted(fn, state, token, flags);
    }

    private static int CustomSource()
    {
        var completion = new Completion();
        var waiting = SourceCaller(completion);
        var t = new Thread(completion.Signal) { IsBackground = true, Name = "Probe-source" };
        t.Start();
        int v = waiting.GetAwaiter().GetResult();
        return t.Join(15000) ? v : -6;
    }

    private static async Task<int> SourceCaller(Completion source)
    {
        int v = await SourceLeaf(source.Pending);                  // @sourceCall
        return v + 2;                                             // @sourceReturn
    }

    private static async ValueTask<int> SourceLeaf(ValueTask<int> input)
    {
        int seed = 19;
        int answer = await input.ConfigureAwait(false);            // @sourceAwait
        int result = seed + answer;                               // @sourceAfter
        return result;
    }

    private static TaskCompletionSource? streamGate;

    private static int OrderedStream()
    {
        // Let the await-foreach consumer suspend before the iterator produces its first item.
        streamGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = StreamConsumer();
        streamGate.SetResult();
        return consumer.GetAwaiter().GetResult();
    }

    private static async IAsyncEnumerable<int> Stream()
    {
        if (streamGate is null) await Task.Yield();
        else await streamGate.Task;
        int value = 27;
        yield return value;                                       // @yieldValue
        yield return 63;                                          // @secondYield
    }

    private static async Task<int> StreamConsumer()
    {
        int total = 0;
        await foreach (int item in Stream())                      // @consume
        {
            total += item;                                        // @consumed
        }
        return total;
    }

    private static int RaceEight()
    {
        var gates = new TaskCompletionSource<int>[8];
        var jobs = new ValueTask<int>[8];
        for (int i = 0; i < 8; i++)
        {
            gates[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            jobs[i] = RacingValue(i + 1, gates[i].Task);
        }
        int total = 0;
        for (int i = 7; i >= 0; i--)
        {
            gates[i].SetResult(i + 1);
            total += jobs[i].AsTask().GetAwaiter().GetResult();
        }
        return total;
    }

    private static async ValueTask<int> RacingValue(int id, Task<int> gate)
    {
        int stamp = id * 100;
        int offset = await gate;                                  // @raceWait
        int result = stamp + offset;                              // @raceDone
        return result;
    }

    private static int pulse;
    private static int ThreadStep()
    {
        var worker = new Thread(PulseWorker) { IsBackground = true, Name = "Probe-pulse" };
        worker.Start();
        if (!Ready.Wait(10000)) return -7;
        int delta = CountPulses();                                // @pulseStart
        File.WriteAllText(tag + ".delta", delta.ToString());      // @pulseEnd
        Finish.Set();
        return worker.Join(15000) ? 59 : -8;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CountPulses()
    {
        int before = Volatile.Read(ref pulse);
        Thread.Sleep(125);
        return Volatile.Read(ref pulse) - before;
    }

    private static void PulseWorker()
    {
        Ready.Set();
        while (!Finish.IsSet)
        {
            Interlocked.Increment(ref pulse);
            Thread.Sleep(1);
        }
    }

    private static readonly ManualResetEventSlim Trigger = new(false);
    private static int Interruption()
    {
        var worker = new Thread(InterruptWorker) { IsBackground = true, Name = "Probe-interrupt" };
        worker.Start();
        if (!Ready.Wait(10000)) return -9;
        int value = StartOther();                                 // @stepStart
        return value + 2;                                         // @stepEnd
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StartOther()
    {
        Trigger.Set();
        return Finish.Wait(6500) ? sum : -10;
    }

    private static void InterruptWorker()
    {
        Ready.Set();
        if (!Trigger.Wait(12000)) return;
        int n = 40;
        sum = n;                                                  // @interrupt
        Finish.Set();
    }

    [System.Diagnostics.DebuggerDisplay("read {Counter}")]
    private sealed class DisplayObject
    {
        public int Counter => Interlocked.Increment(ref sum);
    }
    private static int Display()
    {
        var obj = new DisplayObject();
        GC.KeepAlive(obj);                                        // @display
        File.WriteAllText(tag + ".reads", Volatile.Read(ref sum).ToString());
        return 61;
    }
}
