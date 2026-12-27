```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.22631.6199/23H2/2023Update/SunValley3)
AMD Ryzen 9 7945HX with Radeon Graphics 2.50GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host]   : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method                            | Kind     | Mean       | Error       | StdDev     | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------------------- |--------- |-----------:|------------:|-----------:|------:|--------:|-------:|----------:|------------:|
| **&#39;SELECT 1 on a pooled connection&#39;** | **postgres** | **422.875 μs** |  **56.7319 μs** |  **3.1097 μs** |  **1.00** |    **0.01** |      **-** |   **2.09 KB** |        **1.00** |
| &#39;read one run by id&#39;              | postgres | 605.463 μs | 195.3686 μs | 10.7088 μs |  1.43 |    0.02 |      - |  30.25 KB |       14.50 |
|                                   |          |            |             |            |       |         |        |           |             |
| **&#39;SELECT 1 on a pooled connection&#39;** | **sqlite**   |   **2.038 μs** |   **0.0365 μs** |  **0.0020 μs** |  **1.00** |    **0.00** | **0.0114** |   **1.09 KB** |        **1.00** |
| &#39;read one run by id&#39;              | sqlite   | 116.531 μs | 380.7944 μs | 20.8726 μs | 57.17 |    8.87 |      - |  34.09 KB |       31.17 |
