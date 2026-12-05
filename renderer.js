codexPlus.extension((ctx) => {
  const id = "composer-screen-capture";
  const label = "截图";
  const activePage = '[data-app-shell-active-page="true"]';
  const composerRoot = "[data-codex-composer-root]";
  const editorSelector = '[data-composer-markdown][contenteditable="true"], [data-codex-composer][contenteditable="true"]';
  const leadingSelector = '[data-composer-leading-controls="true"]';
  const addContextSelector = 'button[data-composer-navigation-target="add-context"]';
  const triggerSelector = 'button[data-composer-screen-capture-trigger]';
  const icon = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M14 4h-4L8 7H5a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-3z"/><circle cx="12" cy="13" r="3"/></svg>';
  const errors = {
    busy: "已有截图正在进行。",
    foreground: "无法确认当前的 Codex 窗口。请让 Codex 保持在前台后重试。",
    minimize: "未能最小化 Codex，本次没有截图。",
    desktop: "无法截取当前桌面，或桌面尺寸超出截图范围。",
    helper: "Windows 截图组件未能启动。",
    expired: "截图已过期，请重试。",
    tooLarge: "截图过大，请缩小选区后重试。",
    unsupported: "此拓展目前仅支持 Windows 桌面版 Codex。",
  };
  let menu;
  let pending;
  let disposed = false;

  function create(tag, attrs = {}) {
    const el = document.createElement(tag);
    el.setAttribute("data-codex-plus-ext", id);
    for (const [name, value] of Object.entries(attrs)) el.setAttribute(name, value);
    return el;
  }

  function closeMenu(focus = false) {
    if (!menu) return;
    const { popup, anchor } = menu;
    menu = undefined;
    popup.remove();
    anchor.setAttribute("aria-expanded", "false");
    if (focus && anchor.isConnected) anchor.focus({ preventScroll: true });
  }

  function isCurrent(job) {
    return job.editor.isConnected && job.page.isConnected &&
      job.editor.closest(activePage) === job.page &&
      job.page.getAttribute("data-rail-home-visit") === job.visit &&
      job.editor.closest(composerRoot) === job.root &&
      location.hash === job.hash && job.editor.getClientRects().length > 0;
  }

  async function capture(editor, hide) {
    if (pending) return;
    const page = editor.closest(activePage);
    const root = editor.closest(composerRoot);
    if (!page || !root || !document.hasFocus()) {
      ctx.toast(errors.foreground, { type: "warn" });
      return;
    }
    const job = {
      editor, page, root, visit: page.getAttribute("data-rail-home-visit"), hash: location.hash,
    };
    pending = job;
    try {
      const started = await ctx.backend.call("startCapture", { hide });
      if (started?.error) throw new Error(started.error);
      job.token = started?.token;
      if (!job.token) throw new Error("helper");
      const deadline = Date.now() + 77000;
      let result;
      while (!disposed && Date.now() < deadline) {
        if (!isCurrent(job)) job.switched = true;
        result = await ctx.backend.call("captureStatus", { token: job.token });
        if (result?.state !== "pending") break;
        await new Promise((resolve) => window.setTimeout(resolve, 500));
      }
      if (disposed || result?.state === "cancelled") return;
      if (result?.error) throw new Error(result.error);
      if (result?.state !== "ready") throw new Error("expired");
      if (job.switched || !isCurrent(job)) {
        ctx.toast("聊天已切换，截图没有添加。", { type: "warn" });
        return;
      }
      if (!Number.isInteger(result.chunks) || result.chunks < 1 || result.chunks > 24 ||
          !["image/png", "image/jpeg"].includes(result.mime)) throw new Error("helper");
      const chunks = [];
      for (let index = 0; index < result.chunks; index++) {
        if (disposed) return;
        const part = await ctx.backend.call("captureChunk", { token: job.token, index });
        if (!part?.data) throw new Error(part?.error || "expired");
        chunks.push(part.data);
      }
      if (disposed) return;
      if (job.switched || !isCurrent(job)) {
        ctx.toast("聊天已切换，截图没有添加。", { type: "warn" });
        return;
      }
      const raw = atob(chunks.join(""));
      const bytes = Uint8Array.from(raw, (character) => character.charCodeAt(0));
      const transfer = new DataTransfer();
      const suffix = result.mime === "image/jpeg" ? "jpg" : "png";
      transfer.items.add(new File([bytes], "Screenshot-" + Date.now() + "." + suffix, { type: result.mime }));
      if (document.hasFocus()) editor.focus({ preventScroll: true });
      const event = new ClipboardEvent("paste", {
        bubbles: true, cancelable: true, composed: true, clipboardData: transfer,
      });
      if (editor.dispatchEvent(event)) {
        ctx.toast("当前输入区未接收图片附件。", { type: "warn" });
      }
    } catch (error) {
      if (!disposed) ctx.toast(errors[error?.message] || "未能添加截图，请重试。", { type: "error" });
    } finally {
      if (job.token) void ctx.backend.call("releaseCapture", { token: job.token }).catch(() => {});
      if (pending === job) pending = undefined;
    }
  }

  function openMenu(anchor) {
    if (menu) {
      closeMenu(true);
      return;
    }
    if (pending) {
      ctx.toast(errors.busy, { type: "info" });
      return;
    }
    const root = anchor.closest(composerRoot);
    const editor = [...(root?.querySelectorAll(editorSelector) || [])]
      .find((el) => el.closest(composerRoot) === root && el.getClientRects().length);
    if (!editor || !root.closest(activePage)) return;
    const popup = create("div", { id: id + "-menu", role: "menu", "aria-label": label });
    popup.className = "codex-plus-menu-popover";
    Object.assign(popup.style, { position: "fixed", zIndex: "10000", minWidth: "192px" });
    for (const [hide, title] of [[false, "截图（保留当前窗口）"], [true, "截图（隐藏当前窗口）"]]) {
      const button = create("button", { type: "button", role: "menuitem", tabindex: "-1" });
      button.className = "codex-plus-menu-item";
      button.textContent = title;
      button.addEventListener("click", () => {
        closeMenu();
        void capture(editor, hide);
      });
      popup.append(button);
    }
    anchor.setAttribute("aria-controls", popup.id);
    anchor.setAttribute("aria-expanded", "true");
    document.body.append(popup);
    menu = { popup, anchor, editor };
    const box = anchor.getBoundingClientRect();
    const width = popup.offsetWidth;
    const height = popup.offsetHeight;
    popup.style.left = Math.max(4, Math.min(box.right - width, window.innerWidth - width - 4)) + "px";
    popup.style.top = (box.top >= height + 6 ? box.top - height - 4 : box.bottom + 4) + "px";
    popup.firstElementChild?.focus({ preventScroll: true });
  }

  function mountButtons() {
    const mounted = new Set();
    const composers = new Set();
    for (const native of document.querySelectorAll(`${activePage} ${leadingSelector} ${addContextSelector}`)) {
      const group = native.closest(leadingSelector);
      const root = group?.closest(composerRoot);
      if (!root || composers.has(root) || !native.getClientRects().length) continue;
      composers.add(root);
      let anchor = group.querySelector(triggerSelector);
      if (!anchor) {
        anchor = create("button", {
          type: "button", title: label, "aria-label": label, "aria-haspopup": "menu",
          "aria-expanded": "false", "data-composer-screen-capture-trigger": "",
        });
        anchor.innerHTML = icon;
        anchor.addEventListener("pointerdown", (event) => event.preventDefault());
        anchor.addEventListener("click", (event) => {
          event.preventDefault();
          event.stopPropagation();
          openMenu(anchor);
        });
        // Keep the button inside the native controls track, including stacked composer layouts.
        const neighbor = [...group.children].find((child) => child.contains(native));
        neighbor.after(anchor);
      }
      mounted.add(anchor);
    }
    document.querySelectorAll(triggerSelector).forEach((button) => {
      if (!mounted.has(button)) button.remove();
    });
  }

  ctx.listen(window, "pointerdown", (event) => {
    if (menu && !menu.popup.contains(event.target) && !menu.anchor.contains(event.target)) closeMenu();
  }, true);
  ctx.listen(window, "keydown", (event) => {
    if (!menu) return;
    if (event.key === "Tab") {
      closeMenu(true);
      return;
    }
    if (!["Escape", "ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    if (event.key === "Escape") {
      closeMenu(true);
      return;
    }
    const buttons = [...menu.popup.children];
    const current = buttons.indexOf(document.activeElement);
    const next = event.key === "Home" ? 0 : event.key === "End" ? buttons.length - 1 :
      (current + buttons.length + (event.key === "ArrowDown" ? 1 : -1)) % buttons.length;
    buttons[next]?.focus({ preventScroll: true });
  }, true);
  ctx.listen(window, "resize", () => {
    closeMenu();
    mountButtons();
  });
  ctx.listen(window, "blur", () => closeMenu());
  ctx.onScan(() => {
    mountButtons();
    if (menu && (!menu.anchor.isConnected || !menu.editor.closest(activePage))) closeMenu();
    if (pending && !isCurrent(pending)) pending.switched = true;
  }, { phase: "light" });
  ctx.effect(() => {
    const style = create("style", { id: id + "-style" });
    style.textContent = `
      ${triggerSelector} {
        display: inline-grid; place-items: center; flex: 0 0 auto; align-self: center;
        inline-size: var(--size-token-button-composer, 28px);
        block-size: var(--size-token-button-composer, 28px);
        padding: 0; border: 0; border-radius: 50%; background: transparent;
        color: var(--color-text-tertiary, currentColor); cursor: pointer; -webkit-app-region: no-drag;
      }
      ${triggerSelector}:hover { background: var(--color-token-list-hover-background, var(--codex-plus-bg-hover)); }
      ${triggerSelector}:focus-visible { outline: 2px solid var(--color-ring, currentColor); outline-offset: -2px; }
      ${triggerSelector} svg { width: 16px; height: 16px; pointer-events: none; }
    `;
    document.head.append(style);
    mountButtons();
    return () => {
      disposed = true;
      closeMenu();
      style.remove();
      document.querySelectorAll(triggerSelector).forEach((button) => button.remove());
    };
  });
});
