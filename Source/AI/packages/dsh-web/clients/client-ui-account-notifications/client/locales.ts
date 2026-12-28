export const en = {
  invalidKey: 'DeepSeek rejected the saved API Key. Replace it in account settings.',
  insufficient: 'DeepSeek balance is insufficient. Check billing in account settings.',
  account: 'Open DeepSeek account', close: 'Dismiss notification',
}
export type NotificationKey = keyof typeof en
export const zh: Record<NotificationKey, string> = {
  invalidKey: 'DeepSeek API Key 已失效，请在账号设置中更换。',
  insufficient: 'DeepSeek 余额不足，请前往账号设置查看账单。',
  account: '打开 DeepSeek 账号', close: '关闭通知',
}
