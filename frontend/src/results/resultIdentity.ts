import type { ArtifactProcessorIdentity, BuildIdentity, JitIdentity, OperationResult, RuntimeIdentity } from '../api/types'

export interface ResultIdentitySummary {
  build: BuildIdentity | null
  processors: ArtifactProcessorIdentity[]
  runtime: RuntimeIdentity | null
  jit: JitIdentity | null
  releaseIds: string[]
}

export function summarizeResultIdentities(results: readonly OperationResult[]): ResultIdentitySummary {
  let build: BuildIdentity | null = null
  let runtime: RuntimeIdentity | null = null
  let jit: JitIdentity | null = null
  const processors = new Map<string, ArtifactProcessorIdentity>()
  const releaseIds = new Set<string>()

  for (const result of results) {
    switch (result.resultType) {
      case 'build':
      case 'compile-check':
      case 'generated-source':
        build = result.identity
        releaseIds.add(result.identity.releaseId)
        break
      case 'ast':
      case 'explain':
        if (result.identity) {
          build = result.identity
          releaseIds.add(result.identity.releaseId)
        }
        break
      case 'artifact-transform':
      case 'artifact-render':
      case 'artifact-verification':
        if (result.identity) {
          const key = [result.identity.processorId, result.identity.processorVersion, result.identity.workerImageId].join('\u0000')
          processors.set(key, result.identity)
          releaseIds.add(result.identity.releaseId)
        }
        break
      case 'run':
        runtime = result.identity
        break
      case 'jit':
        runtime = result.identity
        jit = result.identity
        break
    }
  }

  return {
    build,
    processors: [...processors.values()],
    runtime,
    jit,
    releaseIds: [...releaseIds],
  }
}
