import Link from 'next/link';

export function CodeComparison() {
  return (
    <section className="mx-auto max-w-3xl px-6 pt-12 lg:px-8" aria-labelledby="contract-comparison-heading">
      <h2 id="contract-comparison-heading" className="text-2xl font-bold">Why not just use C#?</h2>
      <p className="mt-3">
        C# tests and analyzers can enforce rules too. Calor puts the allowed side effects on the
        function itself and checks supported calls against them. The tradeoff is maintaining another
        language and adding a build dependency.
      </p>
      <p className="mt-3">
        Try one function alongside your C# code. You can stop there. If your current tools already
        cover the rule well, keep it in C#.
      </p>
      <div className="mt-4 flex flex-wrap gap-4">
        <Link className="text-primary underline" href="/docs/guides/adding-calor-to-existing-projects/">Try one file in a C# project</Link>
        <Link className="text-primary underline" href="/docs/getting-started/hello-world/">Run Calor without an agent</Link>
      </div>
    </section>
  );
}
