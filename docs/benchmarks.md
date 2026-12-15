# Glacier.Sql Empirical Benchmarks

All measurements on this page were executed directly in `Release` mode (`-c Release`) using `benchmarks/Glacier.Sql.Benchmarks`.

---

## Reference Workstation

- **CPU:** AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512)
- **Discrete GPU:** NVIDIA GeForce RTX 4060 Laptop GPU (8 GB VRAM, `sm_89`)
- **Integrated GPU:** AMD Radeon 890M Graphics (RDNA 3.5)
- **RAM:** 31 GB
- **OS:** Windows 11 (`10.0.26300.0`)
- **Runtime:** `.NET 10.0.15` (`.NET SDK 11.0.100`, Release x64)

---

## How to Reproduce

Run the direct Release microbenchmark suite (100,000 iterations for lexer/parser, 50,000 iterations for standard query planning, 500–1,000 iterations for end-to-end 200-row execution):

```bash
dotnet run --project benchmarks/Glacier.Sql.Benchmarks/Glacier.Sql.Benchmarks.csproj -c Release
```

Or invoke BenchmarkDotNet:

```bash
dotnet run --project benchmarks/Glacier.Sql.Benchmarks/Glacier.Sql.Benchmarks.csproj -c Release -- --bdn --filter *
```

---

## 1. SQL Tokenization (`SqlLexer.Tokenize`, 100,000 iterations)

| Workload | Throughput | Mean Latency | Allocated / Op |
| :--- | ---: | ---: | ---: |
| Simple `SELECT` | 802,675 ops/s | 1.25 us | 1,184.0 B/op |
| Complex `JOIN` (`GROUP BY`, `AGG`) | 317,694 ops/s | 3.15 us | 5,160.0 B/op |
| `INSERT` Batch | 2,270,379 ops/s | 0.44 us | 1,808.0 B/op |
| `CREATE TABLE` DDL (Constraints) | 1,689,223 ops/s | 0.59 us | 2,072.0 B/op |
| v2.0 Analytical (`CTE+Window+CASE`) | 511,599 ops/s | 1.95 us | 7,016.0 B/op |

---

## 2. AST Generation (`TSqlParser.Parse`, 100,000 iterations)

| Workload | Throughput | Mean Latency | Allocated / Op |
| :--- | ---: | ---: | ---: |
| Simple `SELECT` AST | 885,206 ops/s | 1.13 us | 752.0 B/op |
| Complex `JOIN` AST | 420,899 ops/s | 2.38 us | 1,592.0 B/op |
| `INSERT` Statement AST | 3,024,273 ops/s | 0.33 us | 512.0 B/op |
| `CREATE TABLE` AST | 2,109,447 ops/s | 0.47 us | 664.0 B/op |
| v2.0 Analytical AST (`CTE+Window`) | 1,018,308 ops/s | 0.98 us | 2,864.0 B/op |

---

## 3. Query Plan & Expression Compilation (`QueryPlanner.PlanQuery`)

| Workload | Throughput | Mean Latency | Allocated / Op |
| :--- | ---: | ---: | ---: |
| Plan Simple `SELECT` | 61,614 ops/s | 16.23 us | 20,353.0 B/op |
| Plan Complex `JOIN` | 32,112 ops/s | 31.14 us | 39,993.8 B/op |
| Plan Aggregate + `GROUP BY` | 100,725 ops/s | 9.93 us | 26,988.2 B/op |
| Compile Scalar Expression | 834,071 ops/s | 1.20 us | 2,184.0 B/op |
| Compile Predicate Expression | 675,654 ops/s | 1.48 us | 3,008.0 B/op |
| Plan v2.0 CTE + Window | 7,349 ops/s | 136.07 us | 60,171.4 B/op |
| Plan v2.0 Cost-Reordered 3-Join | 87,302 ops/s | 11.45 us | 37,208.5 B/op |

---

## 4. End-to-End v2.0 Execution (200-row table)

| Workload | Throughput | Mean Latency | Allocated / Op |
| :--- | ---: | ---: | ---: |
| Exec v2.0 Window Partition + Running `SUM` | 7,130 ops/s | 140.24 us | 246,608.1 B/op |
| Exec v2.0 Prepared Statement (`@dept`, `@minSal`) | 55,887 ops/s | 17.89 us | 39,641.0 B/op |
| Exec v2.0 Set Operation (`UNION`) | 15,758 ops/s | 63.46 us | 80,416.9 B/op |
