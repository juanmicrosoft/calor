import Link from 'next/link';

export function CatchBugs() {
  return (
    <section className="mx-auto max-w-3xl px-6 pt-8 lg:px-8" aria-labelledby="effect-example-heading">
      <h2 id="effect-example-heading" className="text-xl font-semibold">What this check misses</h2>
      <p className="mt-3">
        A function that always returns zero can obey the no-output rule. It even meets a second
        rule that says the discount must be nonnegative. Keep a test for the actual rate:
        a $50 order should get a $5 discount.
      </p>
      <p className="mt-3 text-sm text-muted-foreground">
        A rule about the result is a postcondition. By default, Calor checks supported postconditions
        at runtime. Static contract verification is opt-in. See the{' '}
        <Link href="/docs/guides/verification-guarantees/" className="text-primary underline">guide to checks and their limits</Link>.
      </p>
    </section>
  );
}
