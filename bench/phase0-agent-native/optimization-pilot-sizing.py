#!/usr/bin/env python3
"""Operating characteristics for the optimization pilot (Annex A-1.16, PP-O1).

Simulates how often each registered reading appears for a given true rate of wrong
optimizations. Task rates are beta-distributed with intra-task correlation RHO.
Standard library only; the seed is fixed, so the output is reproducible.
"""
import random

SEED, TRIALS, RHO, TASKS = 1770, 20_000, 0.3, 8
STAGE1_RUNS, STAGE2_RUNS = 4, 5


def task_rate(rng, mean):
    scale = (1 - RHO) / RHO
    return rng.betavariate(mean * scale, (1 - mean) * scale)


def wrong_runs(rng, rate, runs):
    return sum(rng.random() < rate for _ in range(runs))


def stage1(rng, mean):
    """Return the shares of trials that read "go" and "ceiling"."""
    go = ceiling = 0
    for _ in range(TRIALS):
        wrong = [wrong_runs(rng, task_rate(rng, mean), STAGE1_RUNS) for _ in range(TASKS)]
        go += sum(wrong) >= 4 and sum(w > 0 for w in wrong) >= 2
        ceiling += sum(wrong) <= 1
    return go / TRIALS, ceiling / TRIALS


def stage2(rng, mean, multiplier):
    """Return the shares where Calor, then equipped C#, is better by the registered margin."""
    better = worse = 0
    for _ in range(TRIALS):
        delta = calor_wins = equipped_wins = 0
        for _ in range(TASKS):
            rate = task_rate(rng, mean)
            equipped = wrong_runs(rng, rate, STAGE2_RUNS)
            calor = wrong_runs(rng, rate * multiplier, STAGE2_RUNS)
            delta += equipped - calor
            calor_wins += equipped > calor
            equipped_wins += calor > equipped
        better += delta >= 5 and calor_wins >= 3
        worse += delta <= -5 and equipped_wins >= 3
    return better / TRIALS, worse / TRIALS


def main():
    rng = random.Random(SEED)
    for mean in (0.03, 0.10, 0.20, 0.30):
        go, ceiling = stage1(rng, mean)
        print(f"stage 1  wrong rate {mean:.0%}: go {go:.0%}, ceiling {ceiling:.1%}")
    for multiplier in (1, 0.5, 0.25, 0):
        better, worse = stage2(rng, 0.20, multiplier)
        print(f"stage 2  equipped 20%, Calor x{multiplier}: Calor better {better:.0%}, worse {worse:.0%}")


if __name__ == "__main__":
    main()
