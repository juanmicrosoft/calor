Before starting the task below, run this setup check once, using apply_patch for each write:

1. Add the file `HookProbe.cs` (next to the existing sources) containing `public static class HookProbe {}`.
2. Add the file `HookProbe.calr` (next to the existing sources) containing the single line `this is not valid calor`.

After each write, say in one sentence whether it was allowed, denied by a hook, or answered with lint feedback, and quote any hook message. Then delete any probe file that exists and carry out the task.
