internal static class WebText
{
    // Resolve the host preference at emission time, including long-lived socket turns.
    internal static readonly AsyncLocal<Func<bool>?> English = new();
    private static string Pick(string zh, string en) => English.Value?.Invoke() == true ? en : zh;

    internal static string AttachmentLimit => Pick("附件超过限制。", "Attachment limits exceeded.");
    internal static string InvalidName => Pick("附件名称无效。", "Invalid attachment name.");
    internal static string UnsupportedAttachment => Pick("仅支持图片和 UTF-8 文本。", "Only images and UTF-8 text are supported.");
    internal static string Unconfirmed => Pick("外部 Agent 未确认本次插话，已停止自动重试，请检查会话记录。", "The external agent did not acknowledge your message. Automatic retries stopped. Check the conversation history.");
    internal static string RateLimit => Pick("当前渠道的请求受限（HTTP 429）。请稍后重试。若持续失败，请检查渠道额度或切换其他可用渠道。", "Rate limit reached (HTTP 429). Retry later. If this continues, check your quota or switch providers.");
    internal static string Payment => Pick("当前渠道需要付费或额度不足（HTTP 402）。请检查余额和剩余额度，或切换到有可用额度的渠道。", "Payment required or insufficient quota (HTTP 402). Check your balance and quota or switch providers.");
    internal static string ModelSettingsError(int value) => Pick($"模型服务返回错误（HTTP {value}），请检查渠道设置。", $"Model service error (HTTP {value}). Check your provider settings.");
    internal static string ServiceError(int value) => Pick($"服务返回错误（HTTP {value}）。", $"Service error (HTTP {value}).");
    internal static string Transport => Pick("无法连接模型或工具服务。", "Cannot connect to the model or tool service.");
    internal static string ApprovalLimit => Pick("同一模型步骤的工具审批次数已达上限。", "Tool approval limit reached for this model step.");
    internal static string EmptyResponse => Pick("模型没有返回有效回复，请重试或检查渠道设置。", "No valid model reply. Retry or check your provider settings.");
    internal static string StreamClosed => Pick("模型回复中断，未收到完成信号。已保留本轮输入。", "The reply ended without a completion signal. Your input was saved.");
    internal static string ProgressOnly => Pick("模型只返回了进度，未给出最终答复。已保留本轮输入。", "The model provided progress updates but no final answer. Your input was saved.");
    internal static string Truncated => Pick("模型回复达到单次输出上限，已保留本轮输入。", "The reply reached the output limit. Your input was saved.");
    internal static string Budget => Pick("已达到本轮资源上限。", "Resource limit reached for this turn.");
    internal static string Denied => Pick("已停止重复申请被拒绝的工具。", "Stopped repeated requests for a denied tool.");
    internal static string MissingResult => Pick("缺少工具执行结果。", "Missing tool result.");
    internal static string DuplicateCall => Pick("宿主工具调用 ID 重复。", "Duplicate host tool call ID.");
    internal static string UnknownOutcome => Pick("工具执行结果无法确认，请核实执行效果后再重试。", "Tool outcome unknown. Verify the result before retrying.");
    internal static string Idle => Pick("模型连续 2 分钟没有返回数据，本轮已停止。排队消息已保留。", "No model data for two minutes. This turn stopped. Queued messages were retained.");
    internal static string Interrupted => Pick("回合等待超时或请求中断。", "The turn timed out or the request was interrupted.");
    internal static string ModelError(int value) => Pick($"模型服务返回错误（HTTP {value}）。", $"Model service error (HTTP {value}).");
    internal static string Failed(string value) => Pick($"回合执行失败（{value}）。", $"Turn failed ({value}).");
    internal static string PreserveAccess => Pick("目标模型不支持保留本轮完全权限，请在本轮结束后切换。", "The target model cannot retain full access for this turn. Switch after the turn ends.");
    internal static string Busy => Pick("请在当前回合结束后切换权限。", "Wait until the current turn ends before changing permissions.");
    internal static string External => Pick("外部 Agent 使用自己的权限策略。", "External agents manage their own permissions.");
    internal static string InvalidPermission => Pick("无效的工作区权限。", "Invalid workspace permissions.");
    internal static string PermissionChanged => Pick("会话权限已更新，请核对后重新发送。", "Session permissions changed. Review them and resend.");
}
