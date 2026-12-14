import Link from 'next/link';
import { Hero } from '@/components/landing/Hero';
import { FirstProgram } from '@/components/landing/FirstProgram';
import { CodeComparison } from '@/components/landing/CodeComparison';
import { CatchBugs } from '@/components/landing/CatchBugs';
import { BenchmarkChart } from '@/components/landing/BenchmarkChart';
import { QuickStart } from '@/components/landing/QuickStart';
import { AskCalor } from '@/components/landing/AskCalor';
import { ScrollDepthTracker } from '@/components/landing/ScrollDepthTracker';

export default function HomePage() {
  return (
    <div className="flex flex-col">
      <ScrollDepthTracker />
      <Hero />
      <section id="explore" aria-labelledby="explore-title" className="mx-auto w-full max-w-5xl scroll-mt-20 px-6 pt-10 lg:px-8">
        <h2 id="explore-title" className="text-balance text-2xl font-bold tracking-tight sm:text-center sm:text-3xl">
          What changes when you design a language for agents?
        </h2>
        <div className="mt-6 grid gap-4 md:grid-cols-3 md:gap-6">
          <div className="border-t-2 border-primary pt-4">
            <span aria-hidden="true" className="font-mono text-sm text-primary">01</span>
            <h3 className="font-semibold">Code that explains its intent</h3>
            <p className="mt-2 text-sm text-muted-foreground">
              A contract tells your agent what a function expects and what it promises to return.
            </p>
          </div>
          <div className="border-t-2 border-primary pt-4">
            <span aria-hidden="true" className="font-mono text-sm text-primary">02</span>
            <h3 className="font-semibold">Freedom within boundaries</h3>
            <p className="mt-2 text-sm text-muted-foreground">
              Let your agent rewrite a calculation. You decide whether it can also write to the console.
            </p>
          </div>
          <div className="border-t-2 border-primary pt-4">
            <span aria-hidden="true" className="font-mono text-sm text-primary">03</span>
            <h3 className="font-semibold">A compiler in the feedback loop</h3>
            <p className="mt-2 text-sm text-muted-foreground">
              Structured diagnostics tell your agent what went wrong and where. It can revise the edit and check again.
            </p>
          </div>
        </div>
        <p className="mt-6 text-center">
          <Link className="font-medium underline underline-offset-4" href="#discount-example">See a change Calor rejects</Link>
        </p>
      </section>
      <FirstProgram />
      <CatchBugs />
      <CodeComparison />
      <QuickStart />
      <BenchmarkChart />
      <AskCalor />
    </div>
  );
}
