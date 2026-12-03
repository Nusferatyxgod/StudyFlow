export const interactiveLimits = { workloads: 50, remainingPairs: 200 } as const
export const backgroundLimits = { workloads: 1000, remainingPairs: 10_000 } as const

export type CalculationStartMode = 'interactive' | 'background' | 'blocked'

/** Chooses a route from the displayed workload counts. The server still validates the request. */
export function calculationStartMode(workloads: number, remainingPairs: number): CalculationStartMode {
  if (!Number.isInteger(workloads) || workloads < 1 || workloads > backgroundLimits.workloads
    || !Number.isInteger(remainingPairs) || remainingPairs < 0 || remainingPairs > backgroundLimits.remainingPairs) return 'blocked'
  return workloads <= interactiveLimits.workloads && remainingPairs <= interactiveLimits.remainingPairs ? 'interactive' : 'background'
}

export function isValidBackgroundBudget(seconds: number) {
  return Number.isInteger(seconds) && seconds >= 5 && seconds <= 1800
}
