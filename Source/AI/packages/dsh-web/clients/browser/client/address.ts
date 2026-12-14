const MAX_ADDRESS_LENGTH = 16_384

export type AddressFailure = 'empty' | 'invalid' | 'protocol' | 'credentials' | 'application-origin'

export function parseAddress(input: string, applicationOrigin: string): { url: URL } | { error: AddressFailure } {
  const text = input.trim()
  if (text === '') return { error: 'empty' }
  if (text.length > MAX_ADDRESS_LENGTH) return { error: 'invalid' }
  const explicitScheme = /^[A-Za-z][A-Za-z\d+.-]*:(?!\d+(?:[/?#]|$))/u.test(text)
  let url: URL
  try { url = new URL(explicitScheme ? text : `https://${text}`) }
  catch { return { error: 'invalid' } }
  if (url.username || url.password) return { error: 'credentials' }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return { error: 'protocol' }
  if (url.origin === applicationOrigin) return { error: 'application-origin' }
  return { url }
}
