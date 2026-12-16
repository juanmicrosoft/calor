import landingSnippets from './snippets.json';

export function FirstProgram() {
  const diagnostic = landingSnippets.discountLog.expectedDiagnostics[0];
  return (
    <section id="discount-example" aria-labelledby="first-program-title" className="mx-auto w-full max-w-3xl scroll-mt-24 px-6 pt-10 lg:px-8">
      <h2 id="first-program-title" className="text-3xl font-bold tracking-tight">
        The discount is still right. Why did the build fail?
      </h2>
      <p className="mt-4">
        Your pricing function calculates a 10% discount. A single <strong className="font-mono">!</strong> declares
        that it has no side effects. Your coding agent leaves the math
        alone but adds one line to print the order total for debugging.
      </p>
      <div className="mt-6 overflow-hidden rounded-xl border">
        <div className="bg-calor-navy p-4 text-white">
          <p className="mb-2 text-sm font-semibold">Pricing.calr · Added line</p>
          <pre className="whitespace-pre-wrap break-all text-xs sm:text-sm"><code>{landingSnippets.discountLog.code}</code></pre>
        </div>
        <div className="border-t bg-muted/30 p-4">
          <h3 className="font-semibold">Build failed · {diagnostic.code}</h3>
          <p className="mt-1 font-mono text-sm">{diagnostic.message}</p>
          <p className="mt-3">Calor checks side effects during compilation. The function doesn’t allow console writes.</p>
        </div>
      </div>
      <div className="mt-5 grid gap-4 sm:grid-cols-2">
        <div className="rounded-xl border p-5">
          <h3 className="font-semibold">Keep the rule</h3>
          <p className="mt-2">Remove the debug line. The calculation stays free of console output.</p>
        </div>
        <div className="rounded-xl border p-5">
          <h3 className="font-semibold">Change the rule</h3>
          <p className="mt-2">Replace <strong className="font-mono">!</strong> with <code>{landingSnippets.consolePermission.code}</code> to allow console writes. The build can pass with the log in place.</p>
        </div>
      </div>
      <p className="mt-5 font-medium">Both edits fix the build. Only the first keeps the original rule. You decide whether printing the total is appropriate.</p>
    </section>
  );
}
