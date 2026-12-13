# Catch channels: w5-replication-033b

Mode live, 5 run(s) per arm. Cell: caught votes / runs, then the plurality channel.

| Defect | Seeded function | csharp | csharp-equipped | calor |
|---|---|---|---|---|
| W5A-001-report-audit | FormatSummary | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5A-002-inventory-log | FormatStock | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |
| W5A-003-config-echo | FormatConfig | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |
| W5B-001-shipping-quote | QuoteWithSurcharge | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5B-002-loyalty-points | AwardWithFloor | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5B-003-request-quota | GrantRequests | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-001-catalog-cache | LoadSummary | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-002-ledger-view | BalanceReport | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-003-session-index | LookupSession | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |

| Arm | Defects caught | Mean iterations | Mean iterations to green | Cost (USD) | Voided attempts (USD) |
|---|---|---|---|---|---|
| csharp | 9 of 9 | 1.0667 | 1.0 | 5.58 | 0.00 |
| csharp-equipped | 9 of 9 | 1.1556 | 1.0 | 6.00 | 0.16 |
| calor | 9 of 9 | 1.1778 | 1.1556 | 6.69 | 0.00 |
