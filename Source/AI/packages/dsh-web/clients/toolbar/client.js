window.__ModuleLoader__.load({
  id: '@common/toolbar',
  factory: require => {
    const React = require('react'), {createPortal} = require('react-dom');
    const {Menu, IconChevronDownOutlineRegular} = require('@deepseek-ai/dsh-client-ui-primitives');
    const Context = React.createContext(null);
    const gap = 6, moreWidth = 32;

    function chooseLayout(width, items, wasCompact = true) {
      const active = items.filter(item => item.full > 0 || item.compact > 0);
      const empty = items.filter(item => item.full === 0 && item.compact === 0).map(item => item.id);
      const required = (list, mode, more = false) => list.reduce((sum, item) => sum + item[mode], more ? moreWidth : 0) +
        gap * Math.max(0, list.length + Number(more) - 1);
      // Restore text with some headroom, so subpixel/font changes do not flicker.
      if (width >= 600 && required(active, 'full') + (wasCompact ? 16 : 0) <= width)
        return {compact: false, hidden: [], empty};
      const hidden = [], visible = [...active];
      if (required(visible, 'compact') <= width) return {compact: true, hidden, empty};
      for (const item of [...active].filter(item => !item.mandatory).sort((a, b) => a.priority - b.priority)) {
        hidden.push(item.id); visible.splice(visible.indexOf(item), 1);
        if (required(visible, 'compact', true) <= width) break;
      }
      return {compact: true, hidden, empty};
    }

    function ToolbarItem({id, label, priority = 50, mandatory = false, order = 500, attention = false, flexible = false, children}) {
      const toolbar = React.useContext(Context), host = React.useRef(null);
      const [container] = React.useState(() => {
        const node = document.createElement('div');
        node.style.cssText = 'display:inline-flex;align-items:center;gap:5px;flex:none;min-width:0;max-width:100%';
        return node;
      });
      React.useLayoutEffect(() => {
        if (!toolbar) return;
        return toolbar.register({id, label, priority, mandatory, order, attention, container, host: host.current});
      }, [toolbar?.register, id, label, priority, mandatory, order, attention, container]);
      React.useLayoutEffect(() => {
        container.style.flex = flexible ? '1 1 0' : 'none';
        container.style.width = flexible ? '100%' : '';
      }, [container, flexible]);
      if (!toolbar) return children;
      const hidden = toolbar.layout.hidden.includes(id);
      const empty = toolbar.layout.empty?.includes(id);
      return React.createElement(React.Fragment, null,
        React.createElement('span', {ref: host, 'data-common-item-host': id,
            style: {display: hidden ? 'none' : 'inline-flex', flex: flexible ? '1 1 0' : 'none', minWidth: 0, order,
            ...(empty ? {position: 'absolute', visibility: 'hidden', pointerEvents: 'none'} : {}),
            ...(id === toolbar.trailing ? {marginLeft: 'auto'} : {})}}),
        createPortal(children, container, id));
    }

    function Toolbar({children, style, expanded = false, ...props}) {
      const root = React.useRef(null), tray = React.useRef(null), button = React.useRef(null), menu = React.useRef(null);
      const items = React.useRef(new Map()), menuHosts = React.useRef(new Map()), observer = React.useRef(null);
      const frame = React.useRef(null), measure = React.useRef(() => {}), layoutRef = React.useRef({compact: true, hidden: []});
      const [layout, setLayout] = React.useState(layoutRef.current), [open, setOpen] = React.useState(false);
      const [revision, setRevision] = React.useState(0);
      const sizes = React.useRef(new Map());
      const internalPointer = React.useRef(null);
      const schedule = React.useCallback(() => {
        if (!root.current) return;
        if (frame.current === null) frame.current = requestAnimationFrame(() => {frame.current = null; measure.current();});
      }, []);
      const register = React.useCallback(item => {
        items.current.set(item.id, item); observer.current?.observe(item.container);
        item.host?.appendChild(item.container); setRevision(value => value + 1); schedule();
        return () => {
          observer.current?.unobserve(item.container); items.current.delete(item.id); sizes.current.delete(item.id);
          item.container.remove(); setRevision(value => value + 1); schedule();
        };
      }, [schedule]);
      // A visible activity control (voice input) sits beside Send, so it leads the right-aligned group.
      // The context meter, when shown, leads that group in turn.
      const shown = id => items.current.has(id) && !layout.hidden.includes(id) && !layout.empty?.includes(id);
      const trailing = ['meter', 'activity'].find(shown) ?? 'send';
      // Registration stays stable while the context publishes placement changes.
      const context = React.useMemo(() => ({register, layout, trailing}), [register, layout, trailing]);
      const place = () => {
        for (const item of items.current.values()) {
          const hidden = layoutRef.current.hidden.includes(item.id);
          const destination = hidden && open ? menuHosts.current.get(item.id) : item.host;
          if (destination && item.container.parentNode !== destination) destination.appendChild(item.container);
          item.container.dataset.commonPlacement = hidden && open ? 'overflow' : 'inline';
          const rect = item.container.getBoundingClientRect(); sizes.current.set(item.id, rect.width);
        }
      };
      measure.current = () => {
        if (!root.current || !tray.current) return;
        const entries = [...items.current.values()].sort((a, b) => a.order - b.order);
        const focused = document.activeElement;
        for (const item of entries) {tray.current.appendChild(item.container); item.container.dataset.commonPlacement = 'inline';}
        root.current.dataset.commonToolbarMode = 'full';
        for (const item of entries) item.full = item.container.getBoundingClientRect().width;
        root.current.dataset.commonToolbarMode = 'compact';
        for (const item of entries) item.compact = item.container.getBoundingClientRect().width;
        const padding = getComputedStyle(root.current);
        const width = root.current.clientWidth - parseFloat(padding.paddingLeft) - parseFloat(padding.paddingRight);
        const next = expanded
          ? {compact: true, hidden: entries.filter(item => !['activity', 'send'].includes(item.id)).map(item => item.id), empty: []}
          : chooseLayout(width, entries, layoutRef.current.compact);
        root.current.dataset.commonMeasuredWidth = String(width);
        layoutRef.current = next;
        root.current.dataset.commonToolbarMode = next.compact ? 'compact' : 'full';
        place();
        setLayout(previous => previous.compact === next.compact && previous.hidden.join('|') === next.hidden.join('|') &&
          previous.empty?.join('|') === next.empty.join('|') ? previous : next);
        if (focused instanceof HTMLElement && entries.some(item => item.container.contains(focused))) {
          const item = entries.find(item => item.container.contains(focused));
          if (next.hidden.includes(item.id) && !open) button.current?.focus(); else focused.focus({preventScroll: true});
        }
      };
      React.useLayoutEffect(() => {place(); schedule();}, [layout, open, revision, expanded]);
      React.useLayoutEffect(() => {
        observer.current = new ResizeObserver(records => {
          if (records.some(record => record.target === root.current ||
            [...items.current.values()].some(item => item.container === record.target &&
              Math.abs((sizes.current.get(item.id) ?? -1) - record.target.getBoundingClientRect().width) > .5))) schedule();
        });
        observer.current.observe(root.current);
        for (const item of items.current.values()) observer.current.observe(item.container);
        document.fonts?.ready.then(schedule);
        return () => {observer.current.disconnect(); cancelAnimationFrame(frame.current); frame.current = null;};
      }, [schedule]);
      React.useLayoutEffect(() => {
        if (!open) return;
        const close = () => {setOpen(false); button.current?.focus();};
        const outside = event => {
          // React preserves ancestry across the original controls' menu portals.
          if (internalPointer.current === event) return;
          if (!menu.current?.contains(event.target) && !button.current?.contains(event.target)) setOpen(false);
        };
        const escape = event => {if (event.key === 'Escape') {event.preventDefault(); close();}};
        menu.current?.querySelector('button:not(:disabled)')?.focus();
        document.addEventListener('pointerdown', outside); document.addEventListener('keydown', escape);
        return () => {document.removeEventListener('pointerdown', outside); document.removeEventListener('keydown', escape);};
      }, [open]);
      const overflow = expanded ? [] : [...items.current.values()].filter(item => layout.hidden.includes(item.id)).sort((a, b) => a.order - b.order);
      const anchor = button.current?.getBoundingClientRect();
      const menuWidth = Math.min(300, window.innerWidth - 16);
      return React.createElement(Context.Provider, {value: context},
        React.createElement('div', {...props, ref: root, 'data-common-toolbar-mode': layout.compact ? 'compact' : 'full',
          onPointerDownCapture: event => {internalPointer.current = event.nativeEvent; props.onPointerDownCapture?.(event);},
          style: {...style, display: 'flex', flexWrap: 'nowrap', alignItems: 'center', gap, minWidth: 0}},
          // Hosts with a brand hero align the native permission/model
          // breakpoints with toolbar mode. Keep that presentation behavior here
          // through the controls slot, without patching the DSH bundle.
          React.createElement('style', null, `
            .heron-ai-model-with-options{display:flex;align-items:center;gap:2px;min-width:0}
            .heron-ai-session-option{display:inline-flex;align-items:center;gap:4px;min-width:0;max-width:160px;height:28px;padding:0 4px 0 8px;border:none;border-radius:var(--dsw-radius-sm);outline:none;background:transparent;color:var(--dsw-alias-label-secondary);font:inherit;font-size:13px;line-height:20px;font-weight:400;white-space:nowrap;cursor:pointer}
            .heron-ai-session-option[aria-pressed]{padding:0 8px}
            @media (hover: hover){.heron-ai-session-option:hover:not(:disabled){background:var(--dsw-alias-interactive-bg-hover)}}
            .heron-ai-session-option[data-open="true"]{background:var(--dsw-alias-interactive-bg-hover)}
            .heron-ai-session-option[aria-pressed="true"]{background:var(--dsw-alias-interactive-bg-hover);color:var(--dsw-alias-label-primary)}
            .heron-ai-session-option:focus-visible{box-shadow:0 0 0 2px var(--dsw-focus-ring-color,var(--dsw-alias-state-business-primary))}
            .heron-ai-session-option:disabled{color:var(--dsw-alias-label-dimmed);cursor:default}
            .heron-ai-session-option-label{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
            .heron-ai-session-option-chevron{display:inline-flex;flex:0 0 auto;color:var(--dsw-alias-label-caption);transition:transform 120ms ease}
            .heron-ai-session-option[data-open="true"] .heron-ai-session-option-chevron{transform:rotate(180deg)}
            [data-common-toolbar-mode="compact"] {--dsh-composer-model-text-display:none;--dsh-composer-model-icon-display:block}
            [data-common-toolbar-mode="compact"] [data-common-placement="inline"] [data-common-tool-label] {display:none}
            [data-common-toolbar-mode] [data-common-placement] [data-slot="conversation.input.permission"] button:has(> span:first-child[aria-hidden]) > span:not([aria-hidden]) {display:block}
            [data-common-toolbar-mode="compact"] [data-common-placement="inline"] [data-slot="conversation.input.permission"] button:has(> span:first-child[aria-hidden]) > span:not([aria-hidden]) {display:none}
            [data-common-toolbar-mode] [data-common-placement] [data-slot="conversation.input.model"] button[aria-haspopup="menu"] {max-width:360px}
          `),
          children,
          React.createElement('div', {ref: tray, 'aria-hidden': true,
            style: {position: 'fixed', visibility: 'hidden', pointerEvents: 'none', display: 'flex', width: 'max-content', left: -10000, top: 0}}),
          overflow.length > 0 && React.createElement('button', {ref: button, type: 'button', title: '更多工具',
            'aria-label': overflow.some(item => item.attention) ? '更多工具 · 有状态需关注' : '更多工具',
            'aria-haspopup': 'dialog', 'aria-expanded': open, onClick: () => setOpen(value => !value),
            style: {width: moreWidth, minWidth: moreWidth, maxWidth: moreWidth, boxSizing: 'border-box', height: 30, padding: 0, flex: 'none', order: 700, border: 0, borderRadius: 6,
              background: 'transparent', color: overflow.some(item => item.attention) ? 'var(--dsw-alias-state-warn-primary)' : 'var(--dsw-alias-label-secondary)', cursor: 'pointer', fontSize: 20}}, '⋯'),
          open && overflow.length > 0 && React.createElement('div', {ref: menu, role: 'dialog', 'aria-label': '更多工具',
            style: {position: 'fixed', zIndex: 1200, width: menuWidth, boxSizing: 'border-box', padding: 8,
              left: Math.max(8, Math.min(anchor?.left ?? 8, window.innerWidth - menuWidth - 8)),
              top: Math.max(8, (anchor?.top ?? 8) - (overflow.length * 64 + 16) - 8),
              maxHeight: 'calc(100vh - 16px)', overflowY: 'auto', borderRadius: 12,
              background: 'var(--dsw-alias-bg-layer-1)', border: '1px solid var(--dsw-alias-border-l2)', boxShadow: '0 8px 28px #0005'}},
            ...overflow.map(item => React.createElement('div', {key: item.id, style: {padding: '4px 8px', minHeight: 64}},
              React.createElement('div', {style: {fontSize: 12, color: 'var(--dsw-alias-label-secondary)', marginBottom: 4}}, item.label),
              React.createElement('div', {ref: node => {if (node) menuHosts.current.set(item.id, node); else menuHosts.current.delete(item.id);}}))))));
    }

    function ComposerToolbar({children, ...props}) {
      const [tools, trailing] = children;
      const [add, file, modes, contexts] = tools.props.children;
      const [right, model, meter, ...send] = trailing.props.children;
      const item = (id, label, priority, order, content, mandatory = false) =>
        React.createElement(ToolbarItem, {key: id, id, label, priority, order, mandatory}, content);
      return React.createElement(Toolbar, props,
        item('attachment', '添加附件与指令', 100, 100, add, true), file, contexts,
        item('permission', '工作区权限', 20, 400, modes.props.children[0]),
        item('plan', '计划模式', 30, 450, modes.props.children[1]),
        item('right', '其他工具', 40, 600, right),
        item('model', '模型与思考强度', 90, 800, model),
        item('meter', '上下文状态', 10, 850, meter),
        item('send', '发送与停止', 100, 900, send, true));
    }
    const noSelection = { current: null };
    const emptyDirectory = { subscribe: () => () => {}, getSnapshot: () => noSelection };

    function SessionEnumOption({ option, value, disabled, title, onSelect }) {
      const [open, setOpen] = React.useState(false);
      React.useEffect(() => { if (disabled) setOpen(false); }, [disabled]);
      const current = option.values.find(item => item.id === value);
      const label = current?.label ?? value ?? option.label;
      const items = React.useMemo(
        () => option.values.map(item => ({ id: item.id, label: item.label })),
        [option.values],
      );
      const showing = open && !disabled;
      return React.createElement(Menu, {
        open: showing,
        items,
        selectedId: value,
        onSelect: id => { setOpen(false); if (id !== value) onSelect(id); },
        onClose: () => setOpen(false),
        side: 'top',
        portal: true,
        anchor: React.createElement('button', {
          type: 'button',
          className: 'heron-ai-session-option',
          'data-open': showing ? 'true' : undefined,
          title,
          'aria-label': `${option.label}: ${label}`,
          'aria-haspopup': 'menu',
          'aria-expanded': showing,
          disabled,
          onClick: () => setOpen(currentOpen => !currentOpen),
        },
          React.createElement('span', { className: 'heron-ai-session-option-label' }, label),
          React.createElement('span', { className: 'heron-ai-session-option-chevron', 'aria-hidden': true },
            React.createElement(IconChevronDownOutlineRegular, null))),
      });
    }

    function SessionOptions({ directory, sessionId, load, save }) {
      const { current } = React.useSyncExternalStore(listener => directory.subscribe(listener), () => directory.getSnapshot());
      const provider = current?.provider, model = current?.model;
      const [result, setResult] = React.useState(null);
      const [busy, setBusy] = React.useState(false);
      const [error, setError] = React.useState('');
      const writing = React.useRef(false), revision = React.useRef(0);
      React.useEffect(() => {
        setError('');
        if (!provider || !model || sessionId === undefined) return;
        const controller = new AbortController();
        let reading = false;
        const refresh = () => {
          if (reading || document.hidden || writing.current) return;
          reading = true;
          const readRevision = revision.current;
          load({ session: sessionId, provider, model }, controller.signal)
            .then(value => {
              if (!controller.signal.aborted && !writing.current && readRevision === revision.current) setResult(value);
            }).catch(failure => { if (!controller.signal.aborted) setError(failure.message); })
            .finally(() => { reading = false; });
        };
        refresh();
        const timer = setInterval(refresh, 5000);
        window.addEventListener('focus', refresh);
        return () => { controller.abort(); clearInterval(timer); window.removeEventListener('focus', refresh); };
      }, [provider, model, sessionId]);
      if (!result || result.provider !== provider || result.model !== model || result.session !== sessionId) return null;
      const update = async (option, value) => {
        revision.current++; writing.current = true; setBusy(true); setError('');
        try {
          const next = await save({ session: sessionId, provider, model, option, value });
          setResult(current => current?.provider === provider && current?.model === model && current?.session === sessionId ? next : current);
        } catch (failure) { setError(failure.message); }
        finally { writing.current = false; setBusy(false); }
      };
      return React.createElement(React.Fragment, null, ...(result.options ?? []).map(option => {
        if (option.kind === 'enum') return React.createElement(SessionEnumOption, {
          key: option.id,
          option,
          value: result.values[option.id],
          disabled: busy,
          title: error || option.label,
          onSelect: value => update(option.id, value),
        });
        return React.createElement('button', {
          key: option.id,
          className: 'heron-ai-session-option',
          title: error || option.label,
          'aria-label': option.label,
          disabled: busy,
          type: 'button',
          'aria-pressed': result.values[option.id],
          onMouseDown: event => event.preventDefault(),
          onClick: () => update(option.id, !result.values[option.id]),
        }, option.icon === 'lightning' && React.createElement('svg', {
          width: 14, height: 14, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', strokeWidth: 1.8,
          strokeLinecap: 'round', strokeLinejoin: 'round', 'aria-hidden': true,
        }, React.createElement('path', { d: 'm13 2-9 12h7l-1 8 10-12h-7l1-8z' })), option.label);
      }));
    }

    function NativeComposerToolbar(controls) {
      const item = (id, label, priority, order, content, mandatory = false) =>
        React.createElement(ToolbarItem, {key: id, id, label, priority, order, mandatory}, content);
      const model = React.createElement('div', { className: 'heron-ai-model-with-options' },
        controls.model, controls.saveOptions && React.createElement(SessionOptions, { directory: controls.directory ?? emptyDirectory,
          sessionId: controls.optionsSessionId, load: controls.loadOptions, save: controls.saveOptions }));
      return React.createElement(Toolbar, {expanded: controls.expanded, style: {width: '100%'}},
        item('attachment', '添加附件与指令', 100, 100, controls.commands, true), controls.fileInput, controls.left,
        item('permission', '工作区权限', 20, 400, controls.permission),
        item('plan', '计划模式', 30, 450, controls.plan),
        item('right', '其他工具', 40, 600, controls.right),
        item('model', '模型与思考强度', 90, 800, model),
        item('meter', '上下文用量', 70, 840, controls.meter),
        React.createElement(ToolbarItem, {key: 'activity', id: 'activity', label: '当前任务', priority: 60, order: 850,
          flexible: controls.expanded}, controls.activity),
        item('send', '发送与停止', 100, 900, controls.submit, true));
    }
    const Hidden = () => null;
    function apply(ctx) {
      const managed = ctx.get('managedHost');
      const pending = new Map();
      const load = (query, signal) => {
        const params = new URLSearchParams(query);
        if (managed?.api) return managed.api('session-options?' + params, undefined, 'GET', signal);
        const url = new URL('heron-ai-session-options', document.baseURI);
        url.search = params;
        return fetch(url, { credentials: 'same-origin', signal }).then(async response => {
          const value = await response.json();
          if (!response.ok) throw Error(value.error ?? '读取会话选项失败');
          return value;
        });
      };
      const save = body => {
        const write = managed?.api
          ? managed.api('session-options', body, 'POST')
          : fetch(new URL('heron-ai-session-options', document.baseURI), {
              method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
            }).then(async response => {
              const result = await response.json();
              if (!response.ok) throw Error(result.error ?? '会话选项设置失败');
              return result;
            });
        pending.set(body.session, write);
        write.finally(() => { if (pending.get(body.session) === write) pending.delete(body.session); }).catch(() => {});
        return write;
      };
      ctx.inject(['conversation'], scope => {
        scope.effect(() => scope.conversation.input.registerBeforeSend(sessionId => pending.get(sessionId)));
      });
      ctx.slots.inject('conversation.input.controls', () => ctx.slots.register({
        name: 'conversation.input.controls', id: 'common-composer-controls', priority: -100,
        inject: sessionId => {
          // Remote proxies do not expose host-local session options.
          if (window.__HERON_AI_EMBEDDED__ || managed?.info.gatewayOnly) return {};
          const directories = ctx.get('modelDirectories');
          let directory;
          try { if (sessionId && directories) directory = directories.directoryFor(sessionId).store; }
          catch { /* the optional session scope may already be leaving */ }
          return { optionsSessionId: sessionId, directory, loadOptions: load, saveOptions: save };
        }
      }, NativeComposerToolbar));
      ctx.slots.inject('conversation.composer.dock', () => {
        const phone = matchMedia('(max-width: 767px)');
        const remote = window.__HERON_AI_REMOTE__;
        const hideStats = window.__HERON_AI_SESSION_VIEW__ || (remote && (remote.layout ?? 'phone') === 'phone') ||
          location.hash === '#heron-ai-view=session' || new URL(location.href).searchParams.get('view') === 'session' ||
          document.documentElement.hasAttribute('data-mobile');
        let releaseStats;
        const update = () => {
          if (hideStats || phone.matches) {
            if (releaseStats) return;
            const slots = ['activity', 'usage'].map((id, order) => ctx.slots.register({
              name: 'conversation.composer.dock', id, order, priority: -100,
            }, Hidden));
            releaseStats = () => { for (const release of slots) release(); };
          } else if (releaseStats) {
            releaseStats();
            releaseStats = undefined;
          }
        };
        update();
        phone.addEventListener('change', update);
        return () => { phone.removeEventListener('change', update); releaseStats?.(); };
      });
    }
    return {inject: ['slots', 'managedHost'], ToolbarItem, ComposerToolbar, NativeComposerToolbar, chooseLayout, apply};
  }
});
