<script setup lang="ts">
import { ref } from 'vue'
import type { ProviderSignIn } from './model-types'
import { CloseIcon } from 'tdesign-icons-vue-next'
const manual = ref(false)
const props = defineProps<{ signIn?: ProviderSignIn; credential: { label: string; placeholder?: string; help_url?: string; help_label?: string }; modelValue: string; saving: boolean; canSave: boolean; error?: string; saveLabel?: string }>()
const emit = defineEmits<{ 'update:modelValue': [value: string]; close: []; save: []; focus: [event: FocusEvent] }>()
function close() {
  if (props.saving || props.signIn?.busy) return
  props.signIn?.cancel()
  emit('close')
}
function useToken() {
  props.signIn?.cancel()
  manual.value = true
}
// The host opens external links from its WebView2 NewWindowRequested handler,
// which receives window.open() calls but not this anchor's own navigation.
const openLogin = () => { if (props.signIn?.url) window.open(props.signIn.url, '_blank', 'noopener,noreferrer') }
const openHelp = () => { if (props.credential.help_url) window.open(props.credential.help_url, '_blank', 'noopener,noreferrer') }
</script>
<template>
  <Teleport to="body"><div class="credential-overlay" role="presentation" @mousedown.self="close">
    <section class="credential-dialog" role="dialog" aria-modal="true" :aria-label="`配置 ${credential.label}`">
      <div class="credential-heading">
        <div>
          <strong>配置 {{ credential.label }}</strong>
          <p>{{ signIn && !manual ? '推荐使用 ' + signIn.label + '，凭据仅保存在本机。' : 'Token 仅保存在本机，不会在界面中回显。' }}</p>
        </div>
        <button class="icon-button" aria-label="关闭 Token 配置" :disabled="saving || signIn?.busy" @click="close"><CloseIcon /></button>
      </div>
      <template v-if="signIn && !manual">
        <p v-if="signIn.pending" class="credential-help" role="status">
          请在浏览器中完成登录，完成后此窗口会自动关闭。
          <a v-if="signIn.url" :href="signIn.url" target="_blank" rel="noopener noreferrer" @click.prevent="openLogin">重新打开登录页</a>
        </p>
        <p v-if="signIn.error || (!signIn.pending && error)" class="credential-help" role="alert">{{ signIn.error || error }}</p>
        <div class="credential-actions">
          <button class="dialog-secondary" :disabled="signIn.busy" @click="useToken">手动输入 Token</button>
          <button class="dialog-primary" :disabled="signIn.busy || signIn.pending" @click="signIn.start">
            {{ signIn.busy ? '处理中…' : signIn.pending ? '等待登录…' : signIn.label }}
          </button>
        </div>
      </template>
      <template v-else>
        <label><span>Token</span><input :value="modelValue" type="password" :aria-label="credential.label" :placeholder="credential.placeholder" autocomplete="off" autocapitalize="off" spellcheck="false" :disabled="saving" @input="emit('update:modelValue', ($event.target as HTMLInputElement).value)" @focus="emit('focus', $event)" @keydown.enter="canSave && !saving && !signIn?.busy && emit('save')" /></label>
        <p v-if="credential.help_url" class="credential-help">没有 Token？前往 <a :href="credential.help_url" target="_blank" rel="noreferrer" @click.prevent="openHelp">{{ credential.help_label || 'Token 管理页' }}</a> 获取。</p>
        <p v-if="error" role="alert">{{ error }}</p>
        <div class="credential-actions">
          <button v-if="signIn" class="dialog-secondary" :disabled="saving || signIn.busy" @click="manual = false">改用 {{ signIn.label }}</button>
          <button v-else class="dialog-secondary" :disabled="saving" @click="close">取消</button>
          <button class="dialog-primary" :disabled="!canSave || saving || signIn?.busy" @click="emit('save')">{{ saving ? '保存中…' : saveLabel || '保存 Token' }}</button>
        </div>
      </template>
    </section>
  </div></Teleport>
</template>
