export const en = {
  nav: 'DeepSeek account', settings: 'Settings', key: 'API Key', getKey: 'Get a DeepSeek API Key',
  save: 'Validate and save', remove: 'Remove local key', loading: 'Checking…', refresh: 'Refresh',
  available: 'Available', missing: 'Configure a DeepSeek API Key to start.', invalidKey: 'DeepSeek rejected the API Key.',
  insufficient: 'DeepSeek balance is insufficient.', rateLimited: 'DeepSeek rate limit reached. Try again later.',
  failed: 'Unable to check DeepSeek. Try again later.', balance: 'Total balance', granted: 'Granted balance',
  toppedUp: 'Topped-up balance', usage: 'Usage and billing', topUp: 'Top up',
}
export type AccountKey = keyof typeof en
export const zh: Record<AccountKey, string> = {
  nav: 'DeepSeek 账号', settings: '设置', key: 'API Key', getKey: '申请 DeepSeek API Key',
  save: '校验并保存', remove: '移除本机密钥', loading: '正在检查…', refresh: '刷新',
  available: '可用', missing: '请配置 DeepSeek API Key。', invalidKey: 'DeepSeek API Key 无效或已失效。',
  insufficient: 'DeepSeek 余额不足。', rateLimited: 'DeepSeek 请求限流，请稍后重试。',
  failed: '暂时无法检查 DeepSeek，请稍后重试。', balance: '总余额', granted: '赠送余额',
  toppedUp: '充值余额', usage: '用量与账单', topUp: '充值',
}
