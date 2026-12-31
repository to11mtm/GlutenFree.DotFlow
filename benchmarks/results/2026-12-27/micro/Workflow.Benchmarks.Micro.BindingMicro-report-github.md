```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.22631.6199/23H2/2023Update/SunValley3)
AMD Ryzen 9 7945HX with Radeon Graphics 2.50GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host]   : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method                                             | Mean           | Error           | StdDev        | Gen0    | Gen1    | Gen2    | Allocated |
|--------------------------------------------------- |---------------:|----------------:|--------------:|--------:|--------:|--------:|----------:|
| &#39;expression {{count &gt; 5}} in Jint&#39;                 |     5,862.2 ns |    14,806.96 ns |     811.62 ns |  0.2441 |       - |       - |   19353 B |
| &#39;property with one reference&#39;                      |       619.8 ns |        93.94 ns |       5.15 ns |  0.0238 |       - |       - |    1864 B |
| &#39;redact 100 KB of text, one secret&#39;                |     3,480.2 ns |       926.29 ns |      50.77 ns |       - |       - |       - |     272 B |
| &#39;redact a JSON array of 5,000 objects, one secret&#39; | 2,392,002.6 ns | 3,854,713.08 ns | 211,289.83 ns | 46.8750 | 15.6250 | 15.6250 | 4656278 B |
