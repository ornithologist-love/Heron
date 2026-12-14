export interface AcpQuotaProvider {
  id: string
  name: string
  icon: string
  order: number
  config?: { title: string; description: string }
  read(): Promise<unknown>
}
export function createAcpQuotaProviders(): AcpQuotaProvider[]
