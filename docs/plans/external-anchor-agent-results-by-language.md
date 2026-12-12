# External anchor: published per-language agent results, and what they do not show

**Issue:** #1829 (epic #1817; cited by #1832).
**Written:** 2026-12-12, by an agent. Documentation only: no agent run, no spend and no external contact.
**Status:** Evidence review. It records what published sources report; it decides nothing about Rust.

The [plan of record](roadmap-0.31-0.39.md) names Rust as the maintainer's reference bar and
treats better agent performance in Rust as a hypothesis. This document collects what published
benchmarks report about coding agents per programming language, with each figure traced to the
table or page it was read from, and states what those figures cannot tell this project.

## 1. Inclusion rule

A number appears in this document only if the author read it in the primary source (the paper,
the official leaderboard or the official repository) while writing, on the date in the search log.
Anything seen only in a search summary, a third-party post or a quoted abstract is listed in
§3.2 "Seen, not read at source", with no number. Figures read from a source's own tables are
copied as printed; where two places in one source disagree, both are given and the disagreement
is flagged. Percentages computed for this document from counts printed in a source are marked
"computed".

## 2. Source table

"Same harness" below means Rust and C# were run by the same authors with the same agent scaffold
and the same model. It never means the same tasks: every source draws different repositories and
issues for each language.

| # | Citation (version or date read) | Benchmark | Task type | Languages | Agents and models | Metric | Rust and C# figures read (location) | Rust and C# both? | Same harness, agent and model? |
|---|---|---|---|---|---|---|---|---|---|
| S1 | Xu, Deng, Li et al., "SWE-Compass: Towards Unified Evaluation of Agentic Coding Abilities for Large Language Models", [arXiv:2511.05459v3](https://arxiv.org/abs/2511.05459v3) (11 Nov 2025), HTML read | SWE-Compass, 2,000 instances from GitHub pull requests (§3) | 8 task types: feature implementation and enhancement, bug fixing, refactoring, performance optimization, code understanding, test generation, configuration and deployment (Table 2) | Python, JavaScript, TypeScript, Java, C, C++, Go, Rust, Kotlin, C# (§3.3.1) | SWE-Agent with 10 models; Claude Code with 5 models (Table 4; model versions in Table 5) | Pass@1 (%) per language (Table 4) | Appendix Table 4. Claude-Sonnet-4: SWE-Agent C# 45.7, Rust 30.9; Claude Code C# 43.2, Rust 28.2. GPT-4.1 (SWE-Agent): C# 46.8, Rust 15.8. Gemini-2.5-Pro (SWE-Agent): C# 40.5, Rust 14.5. Deepseek-V3: SWE-Agent C# 33.4, Rust 9.2; Claude Code C# 16.0, Rust 4.7. In all 15 agent-model rows C# is above Rust. | Yes | Yes, within each row of Table 4 |
| S2 | Li, Li, Zhang, Jin et al. (Microsoft), "RepoLaunch: Automating Build and Management of Code Repositories across Languages and Platforms", [arXiv:2603.05026v4](https://arxiv.org/abs/2603.05026v4) (14 Nov 2026), HTML read | SWE-bench-Live/MultiLang: 1,077 instances from 431 repositories, pull requests sampled July–August 2025, March–April 2026 and July–August 2026 (§3.5) | Issue resolution | C/C++, C#, Java, Go, JS/TS, Rust (§3.5) | SWE-agent, OpenHands and Claude Code with 6, 6 and 5 models (Table 13) | Success rate (%) per language (Table 13) | Appendix I, Table 13. GPT-5.5 (Medium): SWE-agent C# 44.9, Rust 28.1; OpenHands C# 42.3, Rust 29.7; Claude Code C# 39.7, Rust 32.8. Deepseek-v4-Pro: SWE-agent C# 44.9, Rust 34.4; OpenHands 38.5, 28.1; Claude Code 37.2, 29.7. Claude-4.5-Sonnet: SWE-agent C# 20.5, Rust 28.9; OpenHands 17.9, 26.7; Claude Code 14.3, 22.2. Gemini-3-flash: SWE-agent C# 14.3, Rust 37.5; OpenHands 17.9, 35.6. C# is above Rust in 6 of 17 rows (every GPT-5.5 and Deepseek-v4-Pro row) and below in the other 11. | Yes | Yes, within each row of Table 13 |
| S3 | SWE-bench-Live official leaderboard, [swe-bench-live.github.io](https://swe-bench-live.github.io/), data file `reports-0605.jsonl` loaded by the page, read 2026-12-12 | SWE-bench-Live/MultiLang, per-language splits | Issue resolution | Leaderboard splits: C/C++, C#, Java, TS/JS, Go, Rust, plus Python and Windows splits | 21 agent-model entries with a Rust or C# result | Resolved / total instances | Entries dated 2026-06-05, marked verified: Rust out of 64, C# out of 78. SWE-agent + GPT-5.5 (Medium) Rust 18/64, C# 35/78; SWE-agent + Deepseek-v4-Pro 22/64, 35/78; OpenHands + GPT-5.5 19/64, 33/78; Claude Code + GPT-5.5 21/64, 31/78. Entries dated 2026-01-08, no verified flag: Rust out of 45, C# out of 28; e.g. SWE-agent + Claude-4.5-Sonnet 13/45, 6/28; OpenHands + Gemini3-Flash 16/45, 5/28. On each of the 17 entries with both languages, the 2026-06-05 entries have C# above Rust (6 of 6) and the 2026-01-08 entries have Rust above C# (11 of 11), computed from the counts. | Yes | Yes, within each entry, but the two dates use different task sets |
| S4 | Mhatre et al. (Microsoft), "SWE-Sharp-Bench: A Reproducible Benchmark for C# Software Engineering Tasks", [arXiv:2511.02352v3](https://arxiv.org/abs/2511.02352v3) (18 Nov 2025), HTML read | SWE-Sharp-Bench, 150 instances from 17 C# repositories | Issue resolution | C# (Python and Java columns in Table VI are copied from other leaderboards) | SWE-Agent and OpenHands with 9 models; one attempt per instance, 2-hour limit (§IV) | Resolution rate (%) | Table I: GPT-5 SWE-Agent 43.3, OpenHands 47.3; Claude Sonnet 4 SWE-Agent 44.7, OpenHands 40.6; Claude Sonnet 3.7 31.3 on both; GPT-4o 11.3 and 8.0. No Rust. Discrepancy: the text of §IV gives 30.67% for SWE-Agent + Claude Sonnet 3.7 on C#; Tables I and VI give 31.30. | No (C# only) | Not applicable |
| S5 | Zan et al. (ByteDance), "Multi-SWE-bench: A Multilingual Benchmark for Issue Resolving", [arXiv:2504.02605v1](https://arxiv.org/abs/2504.02605v1) (3 Apr 2025), HTML read | Multi-SWE-bench, 1,632 instances; 239 Rust instances (Table 2: 66 easy, 126 medium, 47 hard) | Issue resolution | Java, TypeScript, JavaScript, Go, Rust, C, C++ (Python column is SWE-bench Verified) | MagentLess, MSWE-agent and MopenHands, each with 9 models | Resolved rate (%) (Table 4); average cost per issue in USD (Table 8) | Table 4, Rust column: MopenHands + Claude-3.7-Sonnet 15.90; MopenHands + Claude-3.5-Sonnet 12.13; MSWE-agent + Claude-3.7-Sonnet 6.69; MagentLess + OpenAI-o1 7.11; MagentLess + GPT-4o 5.86. 25 of the 27 Rust cells are below 10. Table 8: Rust cost per issue for MopenHands + Claude-3.7-Sonnet 0.2500. No C#. | No (no C#) | Not applicable |
| S6 | Xiang, He, Wang, Tian, Zhang, "Evaluating and Improving Automated Repository-Level Rust Issue Resolution with LLM-based Agents", [arXiv:2602.22764v1](https://arxiv.org/abs/2602.22764v1) (26 Feb 2026), HTML read | Rust-SWE-bench, 500 tasks from 34 Rust repositories (Table 1) | Issue resolution | Rust | OpenHands, SWE-agent, Agentless, AutoCodeRover and the authors' RustForger, each with Claude-Sonnet-3.7, GPT-4o, o4-mini and Qwen3 (Table 5) | Resolved count and rate (Table 5); average cost and tokens (Table 3) | Table 5: OpenHands + Claude-Sonnet-3.7 106 (21.2%), the best baseline; SWE-agent + Claude-Sonnet-3.7 75 (15.0%); RustForger + Claude-Sonnet-3.7 143 (28.6%); every GPT-4o and Qwen3 baseline at or below 6.6%. Table 3: average cost for OpenHands + Claude-Sonnet-3.7 3.81 (USD). No C#. | No (Rust only) | Not applicable |
| S7 | Khandpur, Lieret, Jimenez, Press, Yang, "SWE-bench Multilingual", official page [swebench.com/multilingual.html](https://www.swebench.com/multilingual.html), read 2026-12-12 (the page cites the SWE-smith paper, arXiv:2504.21798) | SWE-bench Multilingual, 300 tasks from 42 repositories | Issue resolution | C, C++, Go, Java, JavaScript, TypeScript, PHP, Ruby, Rust | SWE-agent + Claude 3.7 Sonnet only, cost limit 2.50 USD ("Results") | Resolution rate | Appendix B, "Resolution rate by language": Rust 25/43 (58.14%), the highest; Java 23/43 (53.49%); C/C++ 12/42 (28.57%), the lowest; total 128/300 (42.67%). No C#. | No (no C#) | Not applicable |

### Notes on reading the sources

- **S1** Per-language instance counts appear only in Figure 1, an image; they were not read, so the
  denominators behind Table 4 are unknown here. Table 4 is labelled Pass@1 although §3.4 scores
  test generation and performance tasks with other metrics; how those tasks enter a language's
  figure is not stated. Appendix A.4 lists standard build commands for Python, JS/TS, Java, Go,
  Rust and C/C++, not for C#.
- **S2 and S3 disagree.** Several leaderboard entries do not match Table 13 of the paper. SWE-agent +
  Claude-4.5-Sonnet has C# 6/28 (21.4%, computed) on the leaderboard and 20.5% in Table 13. The
  leaderboard gives SWE-agent + Claude-4.5-Sonnet, + DeepSeek-V3.1-Terminus and + GPT5.2-Thinking
  identical counts (Rust 13/45, C# 6/28); Table 13 gives them C# rates of 20.5%, 21.8% and 21.8%. Table 13
  does not state its denominators, and its rows appear to mix the two task-set dates. This
  document does not reconcile the two; both are reported as read.
- **S3** The leaderboard is a moving source; the data file name and read date are the only version
  marker available.
- **S6** In the HTML rendering of Table 3, resolved counts carry a stray superscript digit
  ("33 0 (6.60%)"); the counts above come from Table 5, which agrees with Table 3's percentages.
  Author names are taken from the arXiv abstract page metadata.

## 3. Search log

**Date:** 2026-12-12 (America/New_York). All sources in §2 were reached and read on that date.

**Queries** (web search; results used only as leads):

1. "SWE-Sharp-Bench C# benchmark software engineering agents arXiv resolution rate"
2. "Rust SWE-bench benchmark 500 tasks issue resolution coding agents arXiv"
3. "multilingual SWE benchmark includes both C# and Rust issue resolution agents per-language results"
4. "SWE-bench-Live MultiLang C# Rust languages leaderboard"
5. "SWE-Compass benchmark languages C# Rust agent evaluation"

**Direct reads:** arxiv.org abstract and HTML pages for S1, S2, S4, S5, S6 and SWE-smith
(abstract only); swebench.com/multilingual.html; swe-bench-live.github.io with its
`leaderboard.js` and `reports-0605.jsonl`.

**Unreachable:** none. The issue's note that arxiv.org and swebench.com could not be reached in
2026-11 did not recur.

**Leads from the issue, resolved.** The four benchmarks the issue describes from search
summaries are, as read: SWE-bench Multilingual (S7), Multi-SWE-bench (S5), Rust-SWE-bench (S6)
and SWE-Sharp-Bench (S4).

### 3.1 Not read: figures in images

- SWE-Compass Figure 1 (per-language instance counts) and Figure 3 (per-language Pass@1 bars).
- SWE-bench Multilingual Figure 2 (resolution rate by language); its Appendix B table was read instead.

### 3.2 Seen, not read at source

These were seen only in search summaries or third-party pages, or were not opened. No number from
them is used.

- The NeurIPS Datasets and Benchmarks version of Multi-SWE-bench, seen in a search summary
  describing a larger instance count with Python added. Only the arXiv first version (S5) was read.
- The official Multi-SWE-bench leaderboard. A third-party aggregator page (llm-stats) quoting a
  top score was seen in a search summary and is not a primary source.
- Third-party summaries of S1 and S6 (alphaXiv, arxivlens).
- The SWE-bench-Live/MultiLang dataset card on Hugging Face and the RepoLaunch repository README.
- The Aider polyglot leaderboard: reachable, not read; whether it reports per-language results was
  not checked. Its exercise set, as commonly described, has no C#.
- SWE-PolyBench, OmniGIRL, AutoCodeBench and MultiPL-E: recalled as further multilingual code
  benchmarks, not opened. MultiPL-E and AutoCodeBench test single-prompt generation, not agents.

## 4. What these results do not show

1. **Figures from different benchmarks are not comparable.** The sources differ in task type
   (issue resolution against eight task types in S1), repositories, difficulty mix, time window,
   agent scaffold, model, attempt and cost limits, and metric. Rust 58.14% in S7 and Rust 15.90%
   in S5 come from different tasks, agents and models; they show no trend. The same caution holds
   inside S4, whose Python and Java columns are copied from other leaderboards.
2. **Same-harness Rust-versus-C# result: yes**, found on 2026-12-12, in three readings from two
   groups of authors: SWE-Compass Table 4 (S1), RepoLaunch Table 13 (S2) and the SWE-bench-Live
   leaderboard (S3). None runs Rust and C# on the same tasks, so each compares two task sets as
   much as two languages. The readings split by snapshot:
   - S1 (models of mid-2025): C# above Rust in all 15 agent-model rows.
   - S3 entries of 2026-01-08 (45 Rust and 28 C# tasks): Rust above C# in all 11 entries.
   - S3 entries of 2026-06-05 (64 Rust and 78 C# tasks, verified): C# above Rust in all 6.
   - S2 Table 13: mixed, 6 rows with C# above and 11 with Rust above, with unreconciled
     differences from S3.

   The direction follows the task snapshot more than the language. On the evidence read, a
   published result does not establish that agents do better in Rust than in C#, nor the reverse.
   The 28-task C# split and the unreconciled S2–S3 differences make the January Rust lead the
   weakest of these readings.
3. **Issue-resolution rates are not authoring cost per accepted task.** Every rate above is the
   share of tasks whose patch passes hidden tests, mostly for fixes to existing repositories. #1831
   measures what an agent spends to produce new code that is accepted. A language can resolve
   more issues and still cost more per accepted task, or the reverse. S5 Table 8 and S6 Table 3
   report cost per attempted issue, not per accepted task, and have no C#.
4. **Training-corpus size cannot explain a Rust lead.** If agent success tracked the amount of
   public code in a model's training data, the explanation predicts C# at or above Rust, since C#
   is the older and more widely used language. (No corpus measurement was read for this document;
   this is the premise of the argument, not a sourced figure.) A Rust lead, where one appears, needs
   another explanation, such as compiler diagnostics, test tooling or task selection. S7's authors
   name task difficulty and language as factors and cannot separate them ("Results").

## 5. What would confirm or retire Rust as the reference bar

These are evidence conditions, not a decision. Acting on them is the maintainer's call at a
milestone close.

- **Supports Rust as the bar:** a same-harness, same-model result, preferably on matched or
  translated tasks, with Rust success at or above C# and Rust cost no higher. The January 2026
  SWE-bench-Live entries (S3) point this way but rest on 28 C# tasks and are contradicted by the
  later verified entries.
- **Weakens Rust as the bar:** a same-harness, same-model result with Rust clearly below C# on both
  success and cost. S1 and the June 2026 S3 entries show Rust below C# on success; none of them
  reports cost per language, so this condition is met for success only.
- **The #1831 reading:**
  - Rust cost per accepted task at or below C#, with intervals that separate: supports keeping
    Rust as the bar for cost.
  - Rust cost above C#, with intervals that separate: weakens it.
  - Intervals that overlap, or a reading not taken: Rust stays a hypothesis, as the plan of record
    states today.

  In every case #1831 is one model and one task set, and it measures authoring cost, which none of
  the sources in §2 measures.
