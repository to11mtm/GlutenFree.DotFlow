```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.22631.6199/23H2/2023Update/SunValley3)
AMD Ryzen 9 7945HX with Radeon Graphics 2.50GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host]   : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method                                       | Executors | Mean       | Error      | StdDev    | Allocated |
|--------------------------------------------- |---------- |-----------:|-----------:|----------:|----------:|
| **&#39;find the executor that stopped (1 per run)&#39;** | **1000**      |   **1.146 μs** |  **0.2784 μs** | **0.0153 μs** |         **-** |
| **&#39;find the executor that stopped (1 per run)&#39;** | **75000**     | **206.223 μs** | **27.1645 μs** | **1.4890 μs** |         **-** |
