// 詳細ペインの HTML 生成（画像ウィンドウ viewer-glue.js / 動画ウィンドウ video-glue.js 共用）。
// md は get_image_details の戻り値（AiImageMetadata の snake_case JSON）。
window.DetailsRender = (() => {
  'use strict';
  function esc(s) { const d = document.createElement('div'); d.textContent = s == null ? '' : String(s); return d.innerHTML; }
  function row(k, v) { return '<div class="row"><span class="k">' + esc(k) + '</span><span class="v">' + esc(v) + '</span></div>'; }
  // Contex Loop 等の複数シーン構成でホストが挿入する区切り見出し行
  // （"── 共通プレフィックス ──" / "── シーン 1/6 [0:00.0–0:05.0]: id ──"）だけ色を変える。
  function promptHtml(text) {
    return String(text == null ? '' : text).split('\n')
      .map((line) => line.indexOf('──') === 0
        ? '<span class="prompt-scene-header">' + esc(line) + '</span>'
        : esc(line))
      .join('\n');
  }
  // コピーアイコン（重なった 2 枚の四角）。ボタン内にインラインで置く。
  const COPY_ICON = '<svg class="copy-icon" viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round">' +
    '<rect x="5.5" y="5.5" width="8" height="8" rx="1.5"/>' +
    '<path d="M10.5 5.5V3.5a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2"/></svg>';
  // プロンプト欄。見出し行（「プロンプト」「ネガティブ」）の右端に常時コピーボタンを置く（bindCopy で動作を付ける）。
  function promptBlock(label, text, neg) {
    return '<div class="section has-copy"><span>' + esc(label) + '</span>' +
        '<button type="button" class="copy-btn" title="クリップボードにコピー">' + COPY_ICON + '</button></div>' +
      '<div class="prompt' + (neg ? ' neg' : '') + '">' + promptHtml(text) + '</div>';
  }
  // root 内のコピーボタンのクリックを一括で拾い、見出しの直後にある .prompt の本文をクリップボードへ送る。
  // innerHTML を差し替えても効くよう root にデリゲートで 1 回だけ登録する。
  function bindCopy(root) {
    if (!root || root.dataset.copyBound) return;
    root.dataset.copyBound = '1';
    root.addEventListener('click', (e) => {
      const btn = e.target.closest && e.target.closest('.copy-btn');
      if (!btn || !root.contains(btn)) return;
      e.stopPropagation();
      const head = btn.closest('.section');
      const body = head && head.nextElementSibling;
      const text = body && body.classList.contains('prompt') ? body.textContent : '';
      Promise.resolve(window.invoke('copy_text_to_clipboard', { text })).then(() => {
        // アイコンを一時的に「コピーしました」の文字に差し替える
        btn.textContent = 'コピーしました';
        btn.classList.add('done');
        clearTimeout(btn._doneTimer);
        btn._doneTimer = setTimeout(() => { btn.innerHTML = COPY_ICON; btn.classList.remove('done'); }, 1200);
      }).catch(() => {});
    });
    // 本文ドラッグ選択の開始と紛れないようボタン上の mousedown は親へ伝えない。
    root.addEventListener('mousedown', (e) => {
      if (e.target.closest && e.target.closest('.copy-btn')) e.stopPropagation();
    });
  }
  function render(name, md) {
    const parts = ['<div class="name">' + esc(name) + '</div>'];
    if (md) {
      if (md.has_ai_data) {
        if (md.generator) parts.push(row('生成元', md.generator));
        if (md.model) parts.push(row('モデル', md.model));
      }
      parts.push(row('形式', md.format));
      if (md.width && md.height) parts.push(row('画像サイズ', md.width + ' × ' + md.height));
      if (md.has_ai_data) {
        if (md.positive) parts.push(promptBlock('プロンプト', md.positive));
        if (md.negative) parts.push(promptBlock('ネガティブ', md.negative, true));
        const ps = md.parameters || {};
        const keys = Object.keys(ps).filter((k) => k !== 'Model' && k !== 'Generator');
        if (keys.length) {
          parts.push('<div class="section">生成パラメータ</div><div class="grid">');
          for (const k of keys) parts.push('<div class="pk">' + esc(k) + '</div><div class="pv">' + esc(ps[k]) + '</div>');
          parts.push('</div>');
        }
      }
    }
    return parts.join('');
  }
  return { render, promptBlock, bindCopy };
})();
