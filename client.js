window.__ModuleLoader__.load({
  id: '@local/dsh-adsh',
  factory(require) {
    const React = require('react');
    const h = React.createElement;

    const ACCENTS = [
      { name: '淡青', value: '#8CE9E4' },
      { name: '冰蓝', value: '#8CCBFF' },
      { name: '薄荷', value: '#9FE8B0' },
      { name: '琥珀', value: '#FFC66D' },
      { name: '樱粉', value: '#FF9FC4' },
      { name: '薰衣草', value: '#C3B1FF' },
    ];
    const MARQUEE_OPTIONS = [
      { label: '快', ms: 800 },
      { label: '标准', ms: 1500 },
      { label: '慢', ms: 2200 },
    ];
    const DEFAULT_SETTINGS = { accentColor: '#8CE9E4', autoSend: true, marqueeMs: 1500, showHints: true };

    const fetchState = () =>
      fetch('/adsh/state', { cache: 'no-store' })
        .then((r) => (r.ok ? r.json() : null))
        .catch(() => null);

    const postJson = (url, body) =>
      fetch(url, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) })
        .then((r) => r.json());

    // ------------------------------------------------------------ toolbar mode button

    function AdshModeButton() {
      const [state, setState] = React.useState(null);
      const [busy, setBusy] = React.useState(false);
      const timerRef = React.useRef(null);
      const refresh = React.useCallback(() => {
        fetchState().then((s) => { if (s && s.ok) setState(s); });
      }, []);
      React.useEffect(() => {
        refresh();
        const onFocus = () => refresh();
        window.addEventListener('focus', onFocus);
        return () => {
          window.removeEventListener('focus', onFocus);
          if (timerRef.current) { clearTimeout(timerRef.current); timerRef.current = null; }
        };
      }, [refresh]);

      const on = !!(state && state.enabled);
      const ready = !!(state && state.helperReady);
      const accent = (state && state.settings && state.settings.accentColor) || '#8CE9E4';
      const label = on ? (ready ? 'ADSH 模式 · 开' : 'ADSH 模式 · 启动中') : 'ADSH 模式 · 关';
      const toggle = () => {
        if (busy) return;
        setBusy(true);
        const next = !on;
        postJson('/adsh/mode', { enabled: next })
          .then((s) => {
            if (s && s.ok) {
              setState(s);
              if (next) {
                if (timerRef.current) clearTimeout(timerRef.current);
                timerRef.current = setTimeout(refresh, 1600);
              }
            }
          })
          .catch(() => {})
          .finally(() => setBusy(false));
      };

      return h('button', {
        type: 'button',
        title: 'ADSH：任意界面输入 /adst 核验真实性，/adsr 解释；点击切换 ADSH 模式',
        'aria-pressed': on,
        onClick: toggle,
        style: {
          display: 'inline-flex',
          alignItems: 'center',
          gap: '6px',
          height: '28px',
          padding: '0 10px',
          borderRadius: '14px',
          border: '1px solid rgba(128,128,128,0.32)',
          background: on ? accent + '26' : 'transparent',
          color: 'inherit',
          fontSize: '12px',
          lineHeight: 1,
          cursor: busy ? 'default' : 'pointer',
          opacity: busy ? 0.6 : 1,
          fontFamily: 'inherit',
          whiteSpace: 'nowrap',
          transition: 'background 0.18s ease, border-color 0.18s ease',
        },
      },
      h('span', {
        style: {
          width: '7px',
          height: '7px',
          borderRadius: '50%',
          background: on ? (ready ? accent : '#8a8a8a') : 'rgba(128,128,128,0.55)',
          boxShadow: on && ready ? '0 0 6px ' + accent : 'none',
          transition: 'background 0.18s ease',
        },
      }),
      label);
    }

    // ------------------------------------------------------------ settings page widgets

    const SETTINGS_CSS = `
.adsh-set {
  display: flex;
  flex-direction: column;
  gap: 26px;
  width: 100%;
  min-width: 0;
  padding: 8px 0 24px;
  color: var(--dsw-alias-label-primary);
}
.adsh-hero {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin-bottom: -8px;
}
.adsh-hero-title {
  display: flex;
  align-items: center;
  gap: 9px;
  margin: 0;
  font-size: 18px;
  line-height: 28px;
  font-weight: 600;
  letter-spacing: 0.2px;
}
.adsh-hero-dot {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  background: var(--adsh-accent, #8CE9E4);
  box-shadow: 0 0 10px var(--adsh-accent, #8CE9E4);
  flex: none;
}
.adsh-hero-sub {
  margin: 0;
  font-size: 12.5px;
  line-height: 19px;
  color: var(--dsw-alias-label-tertiary);
}
.adsh-group {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}
.adsh-group-title {
  margin: 0;
  font-size: 13px;
  line-height: 22px;
  font-weight: 500;
  color: var(--dsw-alias-label-secondary);
}
.adsh-card {
  min-width: 0;
  padding: 0 18px;
  border: 0.5px solid var(--dsw-alias-settings-card-stroke, rgba(128,128,128,0.28));
  border-radius: var(--dsw-radius-xl, 14px);
  background: var(--dsw-alias-settings-card-fill, transparent);
}
.adsh-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 24px;
  padding: 15px 0;
  border-bottom: 0.5px solid var(--dsw-alias-border-l2, rgba(128,128,128,0.22));
}
.adsh-row:last-child { border-bottom: none; }
.adsh-row-main { min-width: 0; display: flex; flex-direction: column; gap: 3px; }
.adsh-row-title { font-size: 13px; line-height: 20px; font-weight: 500; color: var(--dsw-alias-label-primary); }
.adsh-row-desc { font-size: 12px; line-height: 18px; color: var(--dsw-alias-label-tertiary); }
.adsh-row-side { flex: none; display: flex; align-items: center; gap: 10px; }

.adsh-switch {
  position: relative;
  flex: none;
  width: 38px;
  height: 22px;
  padding: 2px;
  border: none;
  border-radius: 999px;
  background: rgba(128,128,128,0.36);
  cursor: pointer;
  transition: background 0.18s ease;
  outline: none;
}
.adsh-switch:focus-visible { box-shadow: 0 0 0 2px var(--adsh-accent, #8CE9E4); }
.adsh-switch.is-on { background: var(--adsh-accent, #8CE9E4); }
.adsh-switch:disabled { opacity: 0.5; cursor: default; }
.adsh-switch-knob {
  display: block;
  width: 18px;
  height: 18px;
  border-radius: 50%;
  background: #ffffff;
  box-shadow: 0 1px 3px rgba(0,0,0,0.28);
  transition: transform 0.18s ease;
}
.adsh-switch.is-on .adsh-switch-knob { transform: translateX(16px); }

.adsh-swatches { display: flex; align-items: center; gap: 9px; flex-wrap: wrap; justify-content: flex-end; }
.adsh-swatch {
  position: relative;
  width: 28px;
  height: 28px;
  padding: 0;
  border-radius: 50%;
  border: none;
  cursor: pointer;
  outline: none;
  box-shadow: inset 0 0 0 1px rgba(0,0,0,0.12);
  transition: transform 0.15s ease, box-shadow 0.15s ease;
}
.adsh-swatch:hover { transform: scale(1.08); }
.adsh-swatch:focus-visible { box-shadow: 0 0 0 2px var(--dsw-alias-label-primary); }
.adsh-swatch.is-active { box-shadow: 0 0 0 2px var(--dsw-alias-settings-card-fill, #1b1d22), 0 0 0 4px var(--dsw-alias-label-primary); }
.adsh-swatch-check {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  color: #0b1a1c;
  font-size: 14px;
  font-weight: 700;
  line-height: 1;
}
.adsh-current-color { font-size: 12px; color: var(--dsw-alias-label-tertiary); font-variant-numeric: tabular-nums; }

.adsh-segmented {
  display: inline-flex;
  padding: 2px;
  gap: 2px;
  border-radius: 9px;
  background: var(--dsw-alias-bg-layer-3, rgba(128,128,128,0.14));
}
.adsh-seg {
  border: none;
  background: transparent;
  color: var(--dsw-alias-label-secondary);
  font: inherit;
  font-size: 12px;
  line-height: 18px;
  padding: 4px 12px;
  border-radius: 7px;
  cursor: pointer;
  transition: background 0.16s ease, color 0.16s ease;
  outline: none;
}
.adsh-seg:hover { color: var(--dsw-alias-label-primary); }
.adsh-seg:focus-visible { box-shadow: 0 0 0 2px var(--adsh-accent, #8CE9E4); }
.adsh-seg.is-active { background: var(--adsh-accent, #8CE9E4); color: #0b1a1c; font-weight: 600; }

.adsh-status { display: inline-flex; align-items: center; gap: 7px; font-size: 12px; color: var(--dsw-alias-label-secondary); }
.adsh-status-dot { width: 7px; height: 7px; border-radius: 50%; background: rgba(128,128,128,0.55); flex: none; }
.adsh-status-dot.is-ready { background: var(--adsh-accent, #8CE9E4); box-shadow: 0 0 6px var(--adsh-accent, #8CE9E4); }

.adsh-chips { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.adsh-chip {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 3px 9px;
  border-radius: 7px;
  background: color-mix(in srgb, var(--adsh-accent, #8CE9E4) 14%, transparent);
  border: 0.5px solid color-mix(in srgb, var(--adsh-accent, #8CE9E4) 46%, transparent);
  font-size: 12px;
  line-height: 18px;
  color: var(--dsw-alias-label-secondary);
  white-space: nowrap;
}
.adsh-chip code {
  font-family: ui-monospace, "Cascadia Code", Consolas, monospace;
  font-weight: 600;
  color: var(--adsh-accent, #8CE9E4);
  filter: brightness(0.82);
}
.adsh-footnote { margin: 0; font-size: 12px; line-height: 18px; color: var(--dsw-alias-label-tertiary); }
.adsh-error { margin: 0; font-size: 12px; line-height: 18px; color: var(--dsw-alias-state-error-primary, #e5484d); }
.adsh-statline { display: flex; align-items: center; gap: 14px; flex-wrap: wrap; font-size: 12px; color: var(--dsw-alias-label-tertiary); }
.adsh-btn {
  height: 28px;
  padding: 0 13px;
  border-radius: 8px;
  border: 0.5px solid color-mix(in srgb, var(--adsh-accent, #8CE9E4) 52%, transparent);
  background: color-mix(in srgb, var(--adsh-accent, #8CE9E4) 12%, transparent);
  color: var(--dsw-alias-label-primary);
  font: inherit;
  font-size: 12px;
  line-height: 18px;
  cursor: pointer;
  transition: background 0.16s ease, transform 0.12s ease;
  outline: none;
  white-space: nowrap;
}
.adsh-btn:hover:not(:disabled) { background: color-mix(in srgb, var(--adsh-accent, #8CE9E4) 24%, transparent); }
.adsh-btn:focus-visible { box-shadow: 0 0 0 2px var(--adsh-accent, #8CE9E4); }
.adsh-btn:active:not(:disabled) { transform: scale(0.98); }
.adsh-btn:disabled { opacity: 0.45; cursor: default; }
`;

    function AdshSwitch(props) {
      return h('button', {
        type: 'button',
        role: 'switch',
        'aria-checked': props.checked ? 'true' : 'false',
        'aria-label': props.label,
        disabled: !!props.disabled,
        onClick: () => { if (!props.disabled) props.onChange(!props.checked); },
        className: 'adsh-switch' + (props.checked ? ' is-on' : ''),
      }, h('span', { className: 'adsh-switch-knob' }));
    }

    function AdshRow(props) {
      return h('div', { className: 'adsh-row' },
        h('div', { className: 'adsh-row-main' },
          h('div', { className: 'adsh-row-title' }, props.title),
          props.desc ? h('div', { className: 'adsh-row-desc' }, props.desc) : null,
          props.extra || null),
        h('div', { className: 'adsh-row-side' }, props.children));
    }

    function AdshSettingsSection() {
      const [state, setState] = React.useState(null);
      const [busy, setBusy] = React.useState(false);
      const [error, setError] = React.useState('');
      const timerRef = React.useRef(null);
      const refresh = React.useCallback(() => {
        fetchState().then((s) => { if (s && s.ok) setState(s); });
      }, []);
      React.useEffect(() => {
        refresh();
        const onFocus = () => refresh();
        window.addEventListener('focus', onFocus);
        return () => {
          window.removeEventListener('focus', onFocus);
          if (timerRef.current) { clearTimeout(timerRef.current); timerRef.current = null; }
        };
      }, [refresh]);

      const settings = Object.assign({}, DEFAULT_SETTINGS, (state && state.settings) || {});
      const accent = settings.accentColor || '#8CE9E4';
      const on = !!(state && state.enabled);
      const ready = !!(state && state.helperReady);
      const currentAccent = ACCENTS.find((a) => a.value.toUpperCase() === String(accent).toUpperCase());

      const save = (patch) => {
        if (busy) return;
        setError('');
        setBusy(true);
        const prev = state;
        setState((cur) => (cur ? Object.assign({}, cur, { settings: Object.assign({}, cur.settings, patch) }) : cur));
        postJson('/adsh/settings', patch)
          .then((s) => {
            if (s && s.ok) setState(s);
            else throw new Error((s && s.error) || '保存失败');
          })
          .catch((e) => {
            setError((e && e.message) || '保存失败');
            if (prev) setState(prev);
          })
          .finally(() => setBusy(false));
      };

      const toggleMode = () => {
        if (busy) return;
        setBusy(true);
        setError('');
        const next = !on;
        postJson('/adsh/mode', { enabled: next })
          .then((s) => {
            if (s && s.ok) {
              setState(s);
              if (next) {
                if (timerRef.current) clearTimeout(timerRef.current);
                timerRef.current = setTimeout(refresh, 1600);
              }
            }
          })
          .catch(() => setError('切换失败'))
          .finally(() => setBusy(false));
      };

      const modeStatus = !on ? '未开启' : (ready ? '已连接' : '启动中…');

      const startPreview = () => {
        if (busy) return;
        setError('');
        setBusy(true);
        postJson('/adsh/preview', {})
          .then((s) => {
            if (s && s.ok) setState(s);
            else throw new Error((s && s.error) || '无法开始测试');
          })
          .catch((e) => setError((e && e.message) || '无法开始测试'))
          .finally(() => setBusy(false));
      };

      return h('div', { className: 'adsh-set', style: { '--adsh-accent': accent } },
        h('style', null, SETTINGS_CSS),
        h('div', { className: 'adsh-hero' },
          h('h2', { className: 'adsh-hero-title' }, h('span', { className: 'adsh-hero-dot' }), 'ADSH'),
          h('p', { className: 'adsh-hero-sub' }, '在任意界面截屏提问，用 DSH 模型联网核验与解释')),

        h('div', { className: 'adsh-group' },
          h('h3', { className: 'adsh-group-title' }, '模式'),
          h('div', { className: 'adsh-card' },
            h(AdshRow, {
              title: 'ADSH 模式',
              desc: '开启后全局监听指令，并启用走马灯、框选截屏与置顶悬浮窗',
            },
            h('span', { className: 'adsh-status' },
              h('span', { className: 'adsh-status-dot' + (ready ? ' is-ready' : '') }),
              modeStatus),
            h(AdshSwitch, { checked: on, onChange: toggleMode, disabled: busy, label: 'ADSH 模式' })),
            h(AdshRow, {
              title: '触发指令',
              desc: '在任意应用直接键入（不区分大小写），触发后立刻进入截屏流程',
            },
            h('div', { className: 'adsh-chips' },
              h('span', { className: 'adsh-chip' }, h('code', null, '/adst'), '核验真实性'),
              h('span', { className: 'adsh-chip' }, h('code', null, '/adsr'), '解释一下'))),
            state && state.models && state.models.length > 0
              ? h(AdshRow, {
                title: '可用模型',
                desc: '读取自 DSH 的模型配置，默认优先 DeepSeek V4.1 Flash High',
              }, h('span', { className: 'adsh-status' }, state.models.length + ' 个模型'))
              : null)),

        h('div', { className: 'adsh-group' },
          h('h3', { className: 'adsh-group-title' }, '截图设置'),
          h('div', { className: 'adsh-card' },
            h(AdshRow, {
              title: '框选主色',
              desc: '截屏框选界面的边框、角标与提示强调色',
              extra: h('div', { className: 'adsh-current-color' },
                (currentAccent ? currentAccent.name + ' · ' : '') + String(accent).toUpperCase()),
            },
            h('div', { className: 'adsh-swatches', role: 'radiogroup', 'aria-label': '框选主色' },
              ACCENTS.map((a) => h('button', {
                key: a.value,
                type: 'button',
                className: 'adsh-swatch' + (String(accent).toUpperCase() === a.value ? ' is-active' : ''),
                style: { background: a.value },
                title: a.name + ' ' + a.value,
                'aria-label': a.name + ' ' + a.value,
                'aria-checked': String(accent).toUpperCase() === a.value,
                role: 'radio',
                onClick: () => save({ accentColor: a.value }),
              }, String(accent).toUpperCase() === a.value ? h('span', { className: 'adsh-swatch-check' }, '✓') : null)))),
            h(AdshRow, {
              title: '框选后立即发送',
              desc: settings.autoSend
                ? '松开鼠标立刻截图并交给模型'
                : '松开鼠标后可用 Enter 确认发送，拖动可重新框选',
            },
            h(AdshSwitch, { checked: !!settings.autoSend, onChange: (v) => save({ autoSend: v }), disabled: busy, label: '框选后立即发送' })),
            h(AdshRow, {
              title: '显示操作提示',
              desc: '在截屏界面左下角显示框选与确认方式',
            },
            h(AdshSwitch, { checked: !!settings.showHints, onChange: (v) => save({ showHints: v }), disabled: busy, label: '显示操作提示' })),
            h(AdshRow, {
              title: '走马灯时长',
              desc: '触发后屏幕边缘走一圈走马灯的时长',
            },
            h('div', { className: 'adsh-segmented', role: 'radiogroup', 'aria-label': '走马灯时长' },
              MARQUEE_OPTIONS.map((m) => h('button', {
                key: m.ms,
                type: 'button',
                className: 'adsh-seg' + (Number(settings.marqueeMs) === m.ms ? ' is-active' : ''),
                role: 'radio',
                'aria-checked': Number(settings.marqueeMs) === m.ms,
                title: (m.ms / 1000) + ' 秒',
                onClick: () => save({ marqueeMs: m.ms }),
              }, m.label)))),
            h(AdshRow, {
              title: '测试截屏',
              desc: '立即走一遍走马灯与框选界面，完成后按 /adsr 让 AI 解释截图',
            },
            h('button', {
              type: 'button',
              className: 'adsh-btn',
              disabled: busy || !ready,
              onClick: startPreview,
            }, '开始测试')))),

        error ? h('p', { className: 'adsh-error' }, error) : null,
        h('p', { className: 'adsh-footnote' }, '提示词默认附加联网搜索；单次提问累计最多 1000 万 tokens，达到上限自动停止，也可在悬浮窗随时点击「终止」。'));
    }

    function AdshIcon() {
      return h('svg', { width: 16, height: 16, viewBox: '0 0 24 24', fill: 'none', 'aria-hidden': true },
        h('rect', { x: 3, y: 3, width: 18, height: 18, rx: 5, stroke: 'currentColor', strokeWidth: 1.6 }),
        h('path', { d: 'M8 17 L12 7 L16 17 M9.5 14 H14.5', stroke: 'currentColor', strokeWidth: 1.8, strokeLinecap: 'round', strokeLinejoin: 'round' }));
    }

    return {
      inject: ['slots'],
      apply(ctx) {
        ctx.slots.inject('conversation.input.left', () =>
          ctx.slots.register({ name: 'conversation.input.left', id: 'adsh-mode', order: 50 }, AdshModeButton));
        ctx.slots.inject('settings.section', () =>
          ctx.slots.register({ name: 'settings.section', id: 'adsh', order: 90, label: () => 'ADSH' }, AdshSettingsSection));
        ctx.slots.inject('settings.section.icon', () =>
          ctx.slots.register({ name: 'settings.section.icon', id: 'adsh', order: 90 }, AdshIcon));
      },
    };
  },
});
