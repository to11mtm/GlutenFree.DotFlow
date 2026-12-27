```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.22631.6199/23H2/2023Update/SunValley3)
AMD Ryzen 9 7945HX with Radeon Graphics 2.50GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host]   : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method                                              | Nodes | Mean            | Error         | StdDev       | Gen0     | Gen1   | Allocated |
|---------------------------------------------------- |------ |----------------:|--------------:|-------------:|---------:|-------:|----------:|
| **&#39;definition from JSON (2 per start)&#39;**                | **10**    |    **13,797.69 ns** |   **5,504.79 ns** |    **301.74 ns** |   **0.1221** |      **-** |    **9840 B** |
| &#39;validate (1 per start, in the supervisor)&#39;         | 10    |     3,818.10 ns |   1,304.18 ns |     71.49 ns |   0.1526 |      - |   12016 B |
| &#39;stream regions (1 per run and per loop iteration)&#39; | 10    |        95.00 ns |     184.18 ns |     10.10 ns |   0.0086 |      - |     664 B |
| &#39;ancestry of all nodes, new definition (1 per run)&#39; | 10    |    13,042.98 ns |   3,800.21 ns |    208.30 ns |   0.5798 |      - |   44824 B |
| &#39;ancestry of all nodes, known definition&#39;           | 10    |     2,726.48 ns |     327.26 ns |     17.94 ns |   0.0801 |      - |    6344 B |
| &#39;checkpoint to bytes (1 per finished node)&#39;         | 10    |     6,959.79 ns |   2,174.40 ns |    119.19 ns |   0.1297 |      - |   10320 B |
| **&#39;definition from JSON (2 per start)&#39;**                | **100**   |   **120,427.51 ns** |   **3,796.26 ns** |    **208.09 ns** |   **0.9766** |      **-** |   **84128 B** |
| &#39;validate (1 per start, in the supervisor)&#39;         | 100   |    34,737.91 ns |   5,753.09 ns |    315.35 ns |   1.3428 |      - |  106640 B |
| &#39;stream regions (1 per run and per loop iteration)&#39; | 100   |       877.14 ns |     367.60 ns |     20.15 ns |   0.0648 |      - |    4984 B |
| &#39;ancestry of all nodes, new definition (1 per run)&#39; | 100   | 1,223,672.27 ns | 346,031.32 ns | 18,967.14 ns | 117.1875 | 7.8125 | 4064108 B |
| &#39;ancestry of all nodes, known definition&#39;           | 100   |   279,970.63 ns | 363,230.26 ns | 19,909.88 ns |   5.8594 |      - |  450448 B |
| &#39;checkpoint to bytes (1 per finished node)&#39;         | 100   |    50,339.36 ns |  11,295.00 ns |    619.12 ns |   1.0376 |      - |   84072 B |
