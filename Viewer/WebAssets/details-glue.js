// 詳細ペインのグルー（仕様 §6：生成AIメタデータ表示）。
// 一覧ペイン→ホスト→このペインへ 'show_details' イベントで選択が届く（仕様 §0）。
// 抽出は C# 側（AiImageMetadataService, ../chbrowser から移植）が担い、ここは整形表示のみ。
(function () {
  'use strict';
  const invoke = window.invoke;
  const preview = document.getElementById('preview');
  const info = document.getElementById('info');

  function isImage(path) { return /\.(jpe?g|png|gif|webp|bmp|tiff?)$/i.test(path); }
  function isArchive(path) { return /\.(zip|7z|rar)$/i.test(path); }
  // 動画（FileTypes.cs の VideoExts と一致させる）。プレビュー＝シェルサムネイル、
  // メタデータ＝MP4 の ComfyUI prompt 等（get_image_details がコンテナを解釈）。
  function isVideo(path) { return /\.(mp4|m4v|mov|avi|wmv|mkv|webm|mpe?g|ts|m2ts|mts|m2t|vob|3gp|flv|ogv|asf)$/i.test(path); }

  // 一覧ペインと同じく、フォルダー/圧縮ファイルのサムネイル表示は設定で ON/OFF できる。
  // 「一覧でサムネイルが出ているフォルダー/書庫」だけ詳細ペインにも出す、という要件のため
  // ここでもフラグを尊重する（既定は ON。get_view_settings で初期化し、変更通知で追従）。
  let showFolderThumbs = true;
  let showArchiveThumbs = true;
  function applyThumbSettings(vs) {
    if (!vs) return;
    if (typeof vs.folder_thumbnails === 'boolean') showFolderThumbs = vs.folder_thumbnails;
    if (typeof vs.archive_thumbnails === 'boolean') showArchiveThumbs = vs.archive_thumbnails;
  }
  invoke('get_view_settings').then(applyThumbSettings).catch(() => {});

  // 選択が短時間で切り替わったとき、古い非同期サムネイル取得が新しい表示を上書きしないよう
  // 通し番号でガードする。
  let showSeq = 0;

  function fmtSize(bytes) {
    if (bytes == null) return '';
    if (bytes < 1024) return bytes + ' B';
    const u = ['KB', 'MB', 'GB', 'TB'];
    let v = bytes / 1024, i = 0;
    while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
    return v.toFixed(1) + ' ' + u[i];
  }
  function fmtDate(ms) { try { return new Date(ms).toLocaleString('ja-JP'); } catch { return ''; } }

  function srcUrl(path, archivePath) {
    if (archivePath)
      return 'https://file.viewer/raw?a=' + encodeURIComponent(archivePath) + '&i=' + encodeURIComponent(path);
    return 'https://file.viewer/raw?p=' + encodeURIComponent(path);
  }

  // extra: 一覧が添える集計 { total_files, supported_files, sel_size, sel_dirs }（無い場合あり）
  async function show(paths, archivePath, extra) {
    const my = ++showSeq;
    if (!paths || paths.length === 0) {
      preview.innerHTML = '';
      // 未選択時はフォルダーの総ファイル数と、本アプリで表示できるファイル数を出す。
      if (extra && typeof extra.total_files === 'number') {
        info.innerHTML = row('ファイル数', String(extra.total_files)) +
                         row('対応ファイル数', String(extra.supported_files ?? 0));
      } else {
        info.innerHTML = '<div class="muted">ファイルを選択してください</div>';
      }
      return;
    }
    if (paths.length > 1) {
      preview.innerHTML = '';
      // 複数選択：件数と合計サイズ。フォルダーのサイズは数えず「サイズ不明のフォルダ N 個」と添える。
      let sizeText = '';
      if (extra && typeof extra.sel_size === 'number') {
        const dirs = extra.sel_dirs || 0;
        if (extra.sel_size > 0 || dirs === 0) sizeText = fmtSize(extra.sel_size);
        if (dirs > 0) sizeText += (sizeText ? ' + ' : '') + 'サイズ不明のフォルダ' + dirs + '個';
      }
      info.innerHTML = '<div class="muted">' + paths.length + ' 個を選択中</div>' +
                       (sizeText ? row('合計サイズ', sizeText) : '');
      return;
    }

    const path = paths[0];
    const name = path.replace(/[\\/]+$/, '').split(/[\\/]/).pop();

    preview.innerHTML = '';
    if (isImage(path) || isVideo(path)) {
      const img = document.createElement('img');
      // 動画は t= を付けてシェルサムネイルを要求する（t 無しは動画本体のストリーミング配信に
      // なるため <img> では表示できない）。作れない動画は 404 → プレビューなしにする。
      img.onerror = () => img.remove();
      // v=現在時刻：同名で内容が変わったファイルを選び直したとき、古い画像を使い回さない
      img.src = srcUrl(path, archivePath) + (isVideo(path) ? '&t=512' : '') + '&v=' + Date.now();
      preview.appendChild(img);
    }

    if (isImage(path) || isVideo(path)) {
      // メタデータと並行してディスク情報（更新日時）も取る。書庫内は更新日時を持たないので省く。
      let md = null, fi = null;
      try {
        [md, fi] = await Promise.all([
          archivePath
            ? invoke('get_image_details', { archivePath, innerPath: path })
            : invoke('get_image_details', { path }),
          archivePath ? Promise.resolve(null) : invoke('get_file_info', { path }).catch(() => null),
        ]);
      } catch {}
      if (my !== showSeq) return;
      renderImage(name, md, fi);
    } else if (archivePath) {
      // 書庫の中の項目（フォルダー / 非画像ファイル）。ディスク情報は取れないので名前のみ表示し、
      // フォルダーなら一覧と同じく内部フォルダー配下の1枚目をサムネイル表示する。
      renderBasic(name, null);
      if (showFolderThumbs) showArchiveInnerThumb(my, archivePath, path);
    } else {
      let fi = null;
      try { fi = await invoke('get_file_info', { path }); } catch {}
      if (my !== showSeq) return;
      renderBasic(name, fi);
      // フォルダー / 圧縮ファイル（書庫の外で選択されたもの）は、一覧と同じく中の1枚目を
      // サムネイルとしてプレビュー表示する。
      showFolderOrArchiveThumb(my, path, fi);
    }
  }

  // 書庫内フォルダーのサムネイル：その内部フォルダー配下の1枚目を書庫から取得して表示。
  // 選択が非画像ファイルだった場合は該当画像が無く null が返るだけ（サムネイルなし）。
  function showArchiveInnerThumb(my, archivePath, innerPath) {
    invoke('get_archive_first_image', { archivePath, innerPath }).then((inner) => {
      if (my !== showSeq || !inner) return;
      setPreviewThumb('https://file.viewer/raw?a=' + encodeURIComponent(archivePath) +
        '&i=' + encodeURIComponent(inner));
    }).catch(() => {});
  }

  // フォルダー/圧縮ファイルの中の1枚目を取得してプレビューに表示する（一覧の loadThumbHosts 相当）。
  function showFolderOrArchiveThumb(my, path, fi) {
    const isDir = fi && fi.is_dir;
    const arc = !isDir && isArchive(path);
    if (isDir && !showFolderThumbs) return;
    if (arc && !showArchiveThumbs) return;
    if (!isDir && !arc) return;

    if (isDir) {
      invoke('get_folder_first_image', { path }).then((imgPath) => {
        if (my !== showSeq || !imgPath) return;
        setPreviewThumb('https://file.viewer/raw?p=' + encodeURIComponent(imgPath));
      }).catch(() => {});
    } else {
      invoke('get_archive_first_image', { archivePath: path }).then((inner) => {
        if (my !== showSeq || !inner) return;
        setPreviewThumb('https://file.viewer/raw?a=' + encodeURIComponent(path) +
          '&i=' + encodeURIComponent(inner));
      }).catch(() => {});
    }
  }

  // フォルダー/書庫の「中の 1 枚目」プレビュー。必ず &t=（サムネイル指定）を付けて要求する。
  // 1 枚目は動画（.ts 等）のこともあり、t 無しだと配信側が「動画本体のストリーミング」と解釈して
  // ファイル全体（数 GB）を返し、WebView2 がそれを丸ごとメモリに載せようとして
  // OOM（0xE0000008）でプロセスごと落ちる。t 付きならシェルサムネイルの小さな PNG になる。
  function setPreviewThumb(url) {
    preview.innerHTML = '';
    const img = document.createElement('img');
    img.decoding = 'async';
    img.onerror = () => img.remove(); // サムネイルを作れない動画は 404 → プレビューなし
    img.src = url + '&t=512&v=' + Date.now();
    preview.appendChild(img);
  }

  function renderImage(name, md, fi) {
    const parts = ['<div class="name">' + esc(name) + '</div>'];
    if (!md && fi) {
      // メタデータを読めなかったファイルでも、サイズと更新日時は出す。
      if (!fi.is_dir) parts.push(row('サイズ', fmtSize(fi.size)));
      parts.push(row('更新日時', fmtDate(fi.modified_at)));
    }
    if (md) {
      if (md.has_ai_data) {
        if (md.generator) parts.push(row('生成元', md.generator));
        if (md.model) parts.push(row('モデル', md.model));
      }
      parts.push(row('形式', md.format));
      if (md.width && md.height) parts.push(row('画像サイズ', md.width + ' × ' + md.height));
      parts.push(row('サイズ', fmtSize(md.file_size)));
      if (fi && fi.modified_at) parts.push(row('更新日時', fmtDate(fi.modified_at)));

      if (md.has_ai_data) {
        if (md.positive) parts.push(promptBlock('プロンプト', md.positive));
        if (md.negative) parts.push(promptBlock('ネガティブ', md.negative, true));
        const ps = md.parameters || {};
        const keys = Object.keys(ps).filter((k) => k !== 'Model' && k !== 'Generator');
        if (keys.length) {
          parts.push('<div class="section">生成パラメータ</div><div class="grid">');
          for (const k of keys) parts.push(cell(k, ps[k]));
          parts.push('</div>');
        }
      }

      // 生成AIとして解釈できなかったメタデータ (EXIF の撮影機材情報や PNG コメント等)。
      // C# 側 (AiImageMetadataService.OtherMetadata) が表示用に切り詰め済みの値を渡してくる。
      const om = md.other_metadata || {};
      const omKeys = Object.keys(om);
      if (omKeys.length) {
        parts.push('<div class="section">メタデータ</div><div class="grid">');
        for (const k of omKeys) parts.push(cell(k, om[k]));
        parts.push('</div>');
      }
    }
    info.innerHTML = parts.join('');
  }

  function renderBasic(name, fi) {
    const parts = ['<div class="name">' + esc(name) + '</div>'];
    if (fi) {
      parts.push(row('種類', fi.is_dir ? 'フォルダー' : 'ファイル'));
      if (!fi.is_dir) parts.push(row('サイズ', fmtSize(fi.size)));
      parts.push(row('更新日時', fmtDate(fi.modified_at)));
    }
    info.innerHTML = parts.join('');
  }

  function row(k, v) {
    return '<div class="row"><span class="k">' + esc(k) + '</span><span class="v">' + esc(v) + '</span></div>';
  }
  function cell(k, v) {
    return '<div class="pk">' + esc(k) + '</div><div class="pv">' + esc(v) + '</div>';
  }
  // プロンプト欄の HTML とコピーボタンは画像/動画ウィンドウと共用（details-render.js）。
  function promptBlock(label, text, neg) { return window.DetailsRender.promptBlock(label, text, neg); }
  window.DetailsRender.bindCopy(info);
  function esc(s) { const d = document.createElement('div'); d.textContent = s == null ? '' : String(s); return d.innerHTML; }

  function escapeHtml(text) { return esc(text); }

  // ========== タグフィルター（元 viewer 互換・仕様 §7） ==========
  // 元アプリ(index.html)の挙動をそのまま移植：
  //   - Positive / Negative / Model の3タブ
  //   - 各タグはクリックで none → AND → OR → none と循環（Model は none → OR の2状態）
  //   - チェックしたタグは上部サマリにカテゴリ別でリストアップされ × で除去
  //   - 「タグなし」マスター、検索ボックス、「全はずし」ボタン
  // 元アプリは1ドキュメント内で一覧DOMを直接 show/hide していたが、本アプリは
  // 一覧と詳細が別 WebView のため、ここで可視パス集合を算出して host 経由で
  // 一覧ペインへ配信する（apply_tag_filter → tag_filter イベント）。

  const TAG_CATEGORIES = ['positive', 'negative', 'model'];
  const TAG_LABELS = { positive: 'Positive', negative: 'Negative', model: 'Model' };
  // カテゴリ毎の状態循環。Model は1画像1値なので AND は常に空 → 2状態のみ。
  const STATE_CYCLE = {
    positive: ['none', 'and', 'or'],
    negative: ['none', 'and', 'or'],
    model: ['none', 'or'],
  };

  // path -> { positive:Set, negative:Set, model:Set, hasPrompt:bool, mtime:number }
  let tagDataByPath = new Map();
  // 全読み込み中は一覧からのスナップショットを保留し、読み込み完了後にまとめて差分適用する。
  let tagsLoading = false;
  let pendingSnapshot = null;
  // category -> Map<tag, count>
  let allTags = { positive: new Map(), negative: new Map(), model: new Map() };
  // 有効フィルタ。値は 'and' | 'or'。none のタグは入れない。
  let tagCheckedState = { positive: new Map(), negative: new Map(), model: new Map(), noTag: false };
  // サマリに表示中の項目。none に戻してもサマリ内なら残る（× で除去）。
  let summaryList = { positive: new Set(), negative: new Set(), model: new Set(), noTag: false };
  let activeTagTab = 'positive';
  let tagLoadingAbort = null;

  function getTagState(category, tag) { return tagCheckedState[category].get(tag) || 'none'; }

  function cycleTagState(category, tag, fromSummary) {
    const cycle = STATE_CYCLE[category] || ['none', 'and', 'or'];
    const current = getTagState(category, tag);
    const next = cycle[(cycle.indexOf(current) + 1) % cycle.length];
    if (next === 'none') {
      tagCheckedState[category].delete(tag);
      if (!fromSummary) summaryList[category].delete(tag);
    } else {
      tagCheckedState[category].set(tag, next);
      summaryList[category].add(tag);
    }
    updateToggleVisuals(category, tag);
    applyTagFilter();
    updateTabFilterIndicators();
    renderTagFilterSummary();
  }

  function toggleNoTag(fromSummary) {
    const next = !tagCheckedState.noTag;
    tagCheckedState.noTag = next;
    if (next) summaryList.noTag = true;
    else if (!fromSummary) summaryList.noTag = false;
    syncNoTagCheckboxes();
    applyTagFilter();
    updateTabFilterIndicators();
    renderTagFilterSummary();
  }

  function removeFromSummary(category, tag) {
    if (category === '__noTag__') {
      tagCheckedState.noTag = false;
      summaryList.noTag = false;
      syncNoTagCheckboxes();
    } else {
      tagCheckedState[category].delete(tag);
      summaryList[category].delete(tag);
      updateToggleVisuals(category, tag);
    }
    applyTagFilter();
    updateTabFilterIndicators();
    renderTagFilterSummary();
  }

  function updateToggleVisuals(category, tag) {
    const body = document.getElementById('tagFilterBody');
    if (!body) return;
    const state = getTagState(category, tag);
    const label = state === 'none' ? '' : state.toUpperCase();
    body.querySelectorAll('.tag-state-toggle[data-section="' + category + '"]').forEach((el) => {
      if (el.dataset.tag !== tag) return;
      el.dataset.state = state;
      el.className = 'tag-state-toggle state-' + state;
      el.textContent = label;
    });
  }

  function syncNoTagCheckboxes() {
    const body = document.getElementById('tagFilterBody');
    if (!body) return;
    body.querySelectorAll('#tagFilter_noTag').forEach((cb) => { cb.checked = tagCheckedState.noTag; });
    const summary = document.getElementById('tagFilterSummary');
    if (summary) summary.querySelectorAll('input[data-summary-notag="1"]').forEach((cb) => { cb.checked = tagCheckedState.noTag; });
  }

  // タグ正規化（元アプリと同一）。
  function normalizeTag(raw) {
    let tag = raw.trim().toLowerCase();
    if (!tag) return '';
    if (tag.startsWith('<') && tag.endsWith('>')) {
      const inner = tag.slice(1, -1);
      const parts = inner.split(':').map((p) => p.trim());
      if (parts.length >= 3 && parts[0] === 'lora') {
        const name = parts.slice(1, -1).join(':');
        return '<lora:' + name.replace(/[_\s]+/g, ' ').trim() + '>';
      }
    }
    tag = stripWrappers(tag);
    tag = tag.replace(/[_\s]+/g, ' ').trim();
    return tag;
  }

  // 強調・重みの外装を外して素のタグ名にする：
  //   (tag) / ((tag))   A1111 の強調       {tag} / {{{{tag}}}}  NAI の強調
  //   [tag] / [[tag]]   NAI の弱体         (tag:1.2)            A1111 の重み指定
  // 何重に重なっていても、外側から対になっている間は剥がす。
  const WRAP_PAIRS = { '(': ')', '{': '}', '[': ']' };
  function stripWrappers(tag) {
    for (;;) {
      tag = tag.trim();
      const close = WRAP_PAIRS[tag[0]];
      if (close && tag.length >= 2 && tag.endsWith(close)) { tag = tag.slice(1, -1); continue; }
      const weightMatch = tag.match(/^(.+?)\s*:\s*-?\d*\.?\d+\s*$/);
      if (weightMatch && weightMatch[1].trim()) { tag = weightMatch[1]; continue; }
      return tag.trim();
    }
  }

  // ---- タグの切り出し ----
  // 区切りはカンマと改行（行末にカンマが無いプロンプトで、次の行の先頭タグとつながるのを防ぐ）。
  // それに加えて、次の「ひとかたまり」は前後にカンマが無くても独立したタグとして切り出す。
  //   <lora:...> 等の拡張記法（< の直後が「英字:」のもの）
  //   (～:1.2) の重み指定（単なる丸括弧はタグ名の一部に使われるので対象外）
  //   {～} / [～] の NAI 強調・弱体（{{{{masterpiece}}}} のような重ねも 1 かたまり）
  // 括弧は文字単位で対応を数えて閉じ位置を探すので、入れ子があっても壊れない。
  // 複数シーンの区切り見出し行（"── ... ──"）はタグにしない。
  const GROUP_CLOSER = { '(': ')', '{': '}', '[': ']', '<': '>' };
  function findGroupClose(text, start) {
    const open = text[start], close = GROUP_CLOSER[open];
    let depth = 0;
    for (let j = start; j < text.length; j++) {
      const c = text[j];
      if (c === open) depth++;
      else if (c === close && --depth === 0) return j;
    }
    return -1;
  }
  function isGroupToken(seg) {
    switch (seg[0]) {
      case '<': return /^<[a-z_]+:/i.test(seg);
      case '(': return /:\s*-?\d*\.?\d+\s*\)$/.test(seg);
      default: return true; // { } / [ ]
    }
  }
  // 文字列を「かたまり」と「それ以外の地の文」に分ける。
  function tokenizePrompt(text) {
    const tokens = [];
    let plain = '';
    const flush = () => { if (plain) tokens.push({ group: false, text: plain }); plain = ''; };
    for (let i = 0; i < text.length; i++) {
      const c = text[i];
      if (GROUP_CLOSER[c]) {
        const j = findGroupClose(text, i);
        if (j > i) {
          const seg = text.slice(i, j + 1);
          if (isGroupToken(seg)) { flush(); tokens.push({ group: true, text: seg }); i = j; continue; }
        }
      }
      plain += c;
    }
    flush();
    return tokens;
  }
  function splitTags(text) {
    if (!text) return [];
    const out = [];
    for (const tok of tokenizePrompt(String(text))) {
      if (tok.group && tok.text[0] === '<') { out.push(tok.text); continue; }
      // かたまりは外装を外してから分ける（"(a, b:1.2)" のように中にカンマがある場合に備える）
      const body = tok.group ? stripWrappers(tok.text) : tok.text;
      for (const t of body.split(/[,\r\n]+/)) {
        if (t.trim().indexOf('──') === 0) continue;
        out.push(t);
      }
    }
    return out.map((t) => normalizeTag(t))
      // 括弧だけが残った断片（"((a:1.2))" の外側など）はタグにしない
      .filter((t) => t.length > 0 && !/^[()\[\]{}<>\s]*$/.test(t));
  }

  // C# が抽出済みの {positive, negative, model} からカテゴリ別タグを作る。
  function tagsFromEntry(item) {
    const positive = splitTags(item.positive);
    const negative = splitTags(item.negative);
    // Model は元アプリ同様、丸ごと1タグ（カンマ分割・重み除去なし、trim のみ）。
    const modelRaw = (typeof item.model === 'string') ? item.model.trim() : '';
    const model = modelRaw ? [modelRaw] : [];
    return { positive, negative, model };
  }

  async function loadTagsForDirectory() {
    if (tagLoadingAbort) tagLoadingAbort.aborted = true;
    const abort = { aborted: false };
    tagLoadingAbort = abort;

    const body = document.getElementById('tagFilterBody');

    // 状態リセット
    tagDataByPath = new Map();
    allTags = { positive: new Map(), negative: new Map(), model: new Map() };
    tagCheckedState = { positive: new Map(), negative: new Map(), model: new Map(), noTag: false };
    summaryList = { positive: new Set(), negative: new Set(), model: new Set(), noTag: false };
    applyTagFilter(); // 既存の絞り込みを解除

    body.innerHTML = '<div class="tag-filter-loading">タグ読み込み中...</div>';

    tagsLoading = true;
    pendingSnapshot = null;
    let prompts = [];
    try { prompts = await invoke('get_all_image_prompts'); } catch { prompts = []; }
    if (abort.aborted) return;
    if (!Array.isArray(prompts)) prompts = [];

    for (const item of prompts) addIndexEntry(item);
    if (abort.aborted) return;
    tagsLoading = false;
    renderTagFilterUI();
    // 読み込み中に届いたスナップショットがあれば、その時点の一覧に合わせて差分適用。
    if (pendingSnapshot) { const s = pendingSnapshot; pendingSnapshot = null; applyListSnapshot(s); }
  }

  // ---- タグ索引の差分更新（仕様 §7・数千ファイル規模でも全再読込しない） ----
  // 1 件を索引に追加し、タグ件数を増やす。
  function addIndexEntry(item) {
    const tags = tagsFromEntry(item);
    const hasAny = tags.positive.length > 0 || tags.negative.length > 0 || tags.model.length > 0;
    const mtime = typeof item.mtime === 'number' ? item.mtime : 0;
    if (hasAny) {
      tagDataByPath.set(item.path, {
        positive: new Set(tags.positive), negative: new Set(tags.negative),
        model: new Set(tags.model), hasPrompt: true, mtime,
      });
      for (const cat of TAG_CATEGORIES)
        for (const t of tags[cat]) allTags[cat].set(t, (allTags[cat].get(t) || 0) + 1);
    } else {
      tagDataByPath.set(item.path, { positive: new Set(), negative: new Set(), model: new Set(), hasPrompt: false, mtime });
    }
  }
  // 1 件を索引から外し、タグ件数を減らす。ファイルは読まない（削除はこれだけで済む）。
  // 件数が 0 になったタグは項目から消すが、絞り込みに使用中のタグは 0 件のまま残す。
  function removeIndexEntry(path) {
    const data = tagDataByPath.get(path);
    if (!data) return;
    tagDataByPath.delete(path);
    if (!data.hasPrompt) return;
    for (const cat of TAG_CATEGORIES) {
      for (const t of data[cat]) {
        const n = (allTags[cat].get(t) || 0) - 1;
        if (n > 0) allTags[cat].set(t, n);
        else if (getTagState(cat, t) !== 'none') allTags[cat].set(t, 0);
        else allTags[cat].delete(t);
      }
    }
  }
  // 一覧から届いた「現在の画像一覧」[[path, mtime], ...] と索引を突き合わせて差分だけ反映する。
  // 消えたパス＝索引から外す（読み込みなし）、増えたパス＝その分だけメタデータを読む、
  // 更新日時が変わったパス＝外してから読み直す。
  async function applyListSnapshot(images) {
    if (!Array.isArray(images)) return;
    if (tagsLoading) { pendingSnapshot = images; return; }
    const seen = new Set();
    const toRead = [];
    for (const [path, mtime] of images) {
      seen.add(path);
      const cur = tagDataByPath.get(path);
      if (!cur) toRead.push(path);
      else if (cur.mtime && mtime && cur.mtime !== mtime) { removeIndexEntry(path); toRead.push(path); }
    }
    const removed = [];
    for (const path of tagDataByPath.keys()) if (!seen.has(path)) removed.push(path);
    for (const path of removed) removeIndexEntry(path);
    if (removed.length === 0 && toRead.length === 0) return;

    if (toRead.length > 0) {
      const gen = tagLoadingAbort;
      let prompts = [];
      try { prompts = await invoke('get_image_prompts_for', { paths: toRead }); } catch { prompts = []; }
      if (gen !== tagLoadingAbort || tagsLoading) return; // 途中でフォルダーが変わった
      if (Array.isArray(prompts)) for (const item of prompts) addIndexEntry(item);
    }
    refreshTagPanel();
  }
  // タグ項目を描き直す。絞り込みの選択状態・表示中タブ・検索欄の文字・スクロール位置は保つ。
  function refreshTagPanel() {
    const body = document.getElementById('tagFilterBody');
    const searches = {}, scrolls = {};
    if (body) {
      body.querySelectorAll('input[data-search-cat]').forEach((i) => { searches[i.dataset.searchCat] = i.value; });
      body.querySelectorAll('[data-list-cat]').forEach((l) => { scrolls[l.dataset.listCat] = l.scrollTop; });
    }
    renderTagFilterUI();
    if (body) {
      body.querySelectorAll('input[data-search-cat]').forEach((i) => {
        const q = searches[i.dataset.searchCat];
        if (q) { i.value = q; filterTagList(i.dataset.searchCat, q); }
      });
      body.querySelectorAll('[data-list-cat]').forEach((l) => { if (scrolls[l.dataset.listCat]) l.scrollTop = scrolls[l.dataset.listCat]; });
    }
    applyTagFilter(); // 絞り込み中なら新しい索引で可視集合を計算し直して一覧へ再通知
  }

  function renderTagFilterUI() {
    const body = document.getElementById('tagFilterBody');
    if (!body) return;

    const sortByCount = (tagMap) => [...tagMap.entries()].sort((a, b) => b[1] - a[1]);
    const visibleCats = TAG_CATEGORIES.filter((cat) => allTags[cat] && allTags[cat].size > 0);
    if (!visibleCats.includes(activeTagTab)) activeTagTab = visibleCats[0] || 'positive';

    let html = '';

    const noTagCount = [...tagDataByPath.values()].filter((d) => !d.hasPrompt).length;
    if (noTagCount > 0) {
      html += '<div class="tag-filter-notag"><div class="tag-filter-item">' +
        '<input type="checkbox" id="tagFilter_noTag"' + (tagCheckedState.noTag ? ' checked' : '') + '>' +
        '<span class="tag-name">タグなし</span><span class="tag-count">' + noTagCount + '</span>' +
        '</div></div>';
    }

    // タブ列（カテゴリが空でも「フィルター」タイトルと全はずしは表示）
    html += '<div class="tag-filter-tabs">';
    html += '<span class="tag-filter-tabs-title">フィルター<span id="tagFilterStatus"></span></span>';
    for (const cat of visibleCats) {
      const isActive = activeTagTab === cat ? 'active' : '';
      const hasFilter = tagCheckedState[cat].size > 0 ? 'has-filter' : '';
      html += '<div class="tag-filter-tab ' + isActive + ' ' + hasFilter + '" data-tab="' + cat + '">' +
        '<span class="tag-filter-tab-indicator" title="フィルタ適用中">●</span>' +
        '<span>' + escapeHtml(TAG_LABELS[cat] || cat) + '</span></div>';
    }
    html += '<span class="tag-filter-tabs-spacer"></span>';
    html += '<button class="tag-filter-btn" id="tagUncheckAll">全はずし</button>';
    html += '</div>';

    if (visibleCats.length > 0) {
      html += '<div class="tag-filter-panes">';
      for (const cat of visibleCats) {
        const isActive = activeTagTab === cat ? 'active' : '';
        html += '<div class="tag-filter-tab-pane ' + isActive + '" data-tab="' + cat + '">';
        html += '<div class="tag-filter-search"><input type="text" data-search-cat="' + cat + '" placeholder="フィルタ..."></div>';
        html += '<div class="tag-filter-section-list" data-list-cat="' + cat + '">';
        for (const [tag, count] of sortByCount(allTags[cat])) {
          const state = getTagState(cat, tag);
          const label = state === 'none' ? '' : state.toUpperCase();
          html += '<div class="tag-filter-item">' +
            '<span class="tag-state-toggle state-' + state + '" data-section="' + cat + '" data-tag="' + escapeHtml(tag) + '" data-state="' + state + '">' + label + '</span>' +
            '<span class="tag-name" title="' + escapeHtml(tag) + '">' + escapeHtml(tag) + '</span>' +
            '<span class="tag-count">' + count + '</span></div>';
        }
        html += '</div></div>';
      }
      html += '</div>';
    }

    body.innerHTML = html;

    const noTagCb = document.getElementById('tagFilter_noTag');
    if (noTagCb) noTagCb.addEventListener('change', () => toggleNoTag(false));

    const uncheckAllBtn = document.getElementById('tagUncheckAll');
    if (uncheckAllBtn) {
      uncheckAllBtn.addEventListener('click', () => {
        for (const cat of TAG_CATEGORIES) { tagCheckedState[cat].clear(); summaryList[cat].clear(); }
        tagCheckedState.noTag = false;
        summaryList.noTag = false;
        renderTagFilterUI();
        applyTagFilter();
      });
    }

    body.querySelectorAll('.tag-filter-tab-pane .tag-state-toggle').forEach((el) => {
      el.addEventListener('click', () => cycleTagState(el.dataset.section, el.dataset.tag, false));
    });
    body.querySelectorAll('input[data-search-cat]').forEach((input) => {
      input.addEventListener('input', () => filterTagList(input.dataset.searchCat, input.value));
    });
    body.querySelectorAll('.tag-filter-tab').forEach((tabEl) => {
      tabEl.addEventListener('click', () => {
        const tab = tabEl.dataset.tab;
        if (activeTagTab === tab) return;
        activeTagTab = tab;
        body.querySelectorAll('.tag-filter-tab').forEach((t) => t.classList.toggle('active', t.dataset.tab === tab));
        body.querySelectorAll('.tag-filter-tab-pane').forEach((p) => p.classList.toggle('active', p.dataset.tab === tab));
      });
    });

    renderTagFilterSummary();
    updateTagFilterStatus();
  }

  function renderTagFilterSummary() {
    const summary = document.getElementById('tagFilterSummary');
    if (!summary) return;
    let html = '';
    let hasAny = false;

    for (const cat of TAG_CATEGORIES) {
      const tags = [...summaryList[cat]];
      if (tags.length === 0) continue;
      hasAny = true;
      html += '<div class="tag-filter-summary-group">';
      html += '<div class="tag-filter-summary-group-title">' + escapeHtml(TAG_LABELS[cat]) + '</div>';
      html += '<div class="tag-filter-summary-items">';
      for (const tag of tags) {
        const state = getTagState(cat, tag);
        const label = state === 'none' ? '' : state.toUpperCase();
        const count = allTags[cat].get(tag) || 0;
        html += '<div class="tag-filter-item">' +
          '<span class="tag-state-toggle state-' + state + '" data-section="' + cat + '" data-tag="' + escapeHtml(tag) + '" data-state="' + state + '" data-summary="1">' + label + '</span>' +
          '<span class="tag-name" title="' + escapeHtml(tag) + '">' + escapeHtml(tag) + '</span>' +
          '<span class="tag-count">' + count + '</span>' +
          '<span class="tag-summary-remove" data-section="' + cat + '" data-tag="' + escapeHtml(tag) + '" title="フィルタから外す">×</span>' +
          '</div>';
      }
      html += '</div></div>';
    }

    if (summaryList.noTag) {
      hasAny = true;
      const noTagCount = [...tagDataByPath.values()].filter((d) => !d.hasPrompt).length;
      html += '<div class="tag-filter-summary-group">';
      html += '<div class="tag-filter-summary-group-title">タグなし</div>';
      html += '<div class="tag-filter-summary-items"><div class="tag-filter-item">' +
        '<input type="checkbox" data-summary-notag="1"' + (tagCheckedState.noTag ? ' checked' : '') + '>' +
        '<span class="tag-name">タグなし</span><span class="tag-count">' + noTagCount + '</span>' +
        '<span class="tag-summary-remove" data-summary-notag="1" title="フィルタから外す">×</span>' +
        '</div></div></div>';
    }

    summary.innerHTML = html;
    summary.classList.toggle('empty', !hasAny);

    summary.querySelectorAll('.tag-state-toggle').forEach((el) => {
      el.addEventListener('click', () => cycleTagState(el.dataset.section, el.dataset.tag, true));
    });
    summary.querySelectorAll('input[data-summary-notag="1"]').forEach((cb) => {
      cb.addEventListener('change', () => toggleNoTag(true));
    });
    summary.querySelectorAll('.tag-summary-remove').forEach((btn) => {
      btn.addEventListener('click', () => {
        if (btn.dataset.summaryNotag === '1') removeFromSummary('__noTag__', null);
        else removeFromSummary(btn.dataset.section, btn.dataset.tag);
      });
    });
  }

  function filterTagList(category, query) {
    const body = document.getElementById('tagFilterBody');
    if (!body) return;
    const list = body.querySelector('[data-list-cat="' + category + '"]');
    if (!list) return;
    const q = query.toLowerCase().trim();
    list.querySelectorAll('.tag-filter-item').forEach((item) => {
      const toggle = item.querySelector('[data-tag]');
      const tag = toggle ? toggle.dataset.tag : '';
      item.style.display = (!q || tag.includes(q)) ? '' : 'none';
    });
  }

  function updateTabFilterIndicators() {
    const body = document.getElementById('tagFilterBody');
    if (!body) return;
    body.querySelectorAll('.tag-filter-tab').forEach((tabEl) => {
      tabEl.classList.toggle('has-filter', tagCheckedState[tabEl.dataset.tab].size > 0);
    });
  }

  // 絞り込みを実行。可視パス集合を算出し、host 経由で一覧へ配信する。
  function applyTagFilter() {
    const filtersByCat = {};
    let totalActive = 0;
    for (const cat of TAG_CATEGORIES) {
      const andSet = new Set();
      const orSet = new Set();
      for (const [tag, state] of tagCheckedState[cat]) {
        if (state === 'and') andSet.add(tag);
        else if (state === 'or') orSet.add(tag);
      }
      filtersByCat[cat] = { andSet, orSet };
      totalActive += andSet.size + orSet.size;
    }
    const anyChecked = totalActive > 0 || tagCheckedState.noTag;

    if (!anyChecked) {
      invoke('apply_tag_filter', { active: false, paths: [] }).catch(() => {});
      updateTagFilterStatus(tagDataByPath.size, tagDataByPath.size);
      return;
    }

    const matched = [];
    for (const [path, data] of tagDataByPath) {
      let show;
      if (!data.hasPrompt) {
        show = tagCheckedState.noTag; // タグなし画像は noTag チェック時のみ
      } else if (totalActive === 0 && tagCheckedState.noTag) {
        show = false; // noTag のみ有効ならタグ付き画像は除外
      } else {
        show = true;
        for (const cat of TAG_CATEGORIES) {
          const { andSet, orSet } = filtersByCat[cat];
          for (const tag of andSet) { if (!data[cat].has(tag)) { show = false; break; } }
          if (!show) break;
          if (orSet.size > 0) {
            let matchAny = false;
            for (const tag of orSet) { if (data[cat].has(tag)) { matchAny = true; break; } }
            if (!matchAny) { show = false; break; }
          }
        }
      }
      if (show) matched.push(path);
    }

    invoke('apply_tag_filter', { active: true, paths: matched }).catch(() => {});
    updateTagFilterStatus(matched.length, tagDataByPath.size);
  }

  function updateTagFilterStatus(visible, total) {
    const status = document.getElementById('tagFilterStatus');
    if (!status) return;
    const anyActive = tagCheckedState.noTag || TAG_CATEGORIES.some((c) => tagCheckedState[c].size > 0);
    status.textContent = anyActive ? ('(' + visible + '/' + total + ')') : '';
  }

  // パネル高さのドラッグリサイズ（元アプリ互換）。
  function setupTagPanelResizer() {
    const resizer = document.getElementById('tagFilterPanelResizer');
    const panel = document.getElementById('tagFilterPanel');
    if (!resizer || !panel) return;
    let resizing = false, startY = 0, startH = 0;
    resizer.addEventListener('mousedown', (e) => {
      resizing = true; startY = e.clientY; startH = panel.offsetHeight;
      resizer.classList.add('dragging');
      document.body.style.cursor = 'ns-resize';
      document.body.style.userSelect = 'none';
      e.preventDefault();
    });
    document.addEventListener('mousemove', (e) => {
      if (!resizing) return;
      const delta = startY - e.clientY; // 上方向ドラッグで拡大
      const maxH = window.innerHeight - 80;
      panel.style.height = Math.max(36, Math.min(maxH, startH + delta)) + 'px';
    });
    document.addEventListener('mouseup', () => {
      if (!resizing) return;
      resizing = false;
      resizer.classList.remove('dragging');
      document.body.style.cursor = '';
      document.body.style.userSelect = '';
    });
  }

  // プレビュー画像領域の高さをドラッグで変更（元 viewer 互換）。
  function setupPreviewResizer() {
    const resizer = document.getElementById('previewResizer');
    const preview = document.getElementById('preview');
    if (!resizer || !preview) return;
    let resizing = false, startY = 0, startH = 0;
    resizer.addEventListener('mousedown', (e) => {
      resizing = true; startY = e.clientY; startH = preview.offsetHeight;
      resizer.classList.add('dragging');
      document.body.style.cursor = 'ns-resize';
      document.body.style.userSelect = 'none';
      e.preventDefault();
    });
    document.addEventListener('mousemove', (e) => {
      if (!resizing) return;
      const newH = Math.max(40, startH + (e.clientY - startY));
      preview.style.height = newH + 'px';
    });
    document.addEventListener('mouseup', () => {
      if (!resizing) return;
      resizing = false;
      resizer.classList.remove('dragging');
      document.body.style.cursor = '';
      document.body.style.userSelect = '';
    });
  }

  setupPreviewResizer();
  setupTagPanelResizer();
  renderTagFilterUI(); // 初期空タブ列を描画

  if (window.__TAURI__ && window.__TAURI__.event) {
    window.__TAURI__.event.listen('show_details', (e) => {
      const p = e && e.payload;
      show(p && p.paths, p && p.archive_path, p);
    });
    // フォルダーが変わったらタグ一覧を再構築（仕様 §7）。
    window.__TAURI__.event.listen('folder_changed', () => loadTagsForDirectory());
    // 同じフォルダー内の増減・更新は一覧のスナップショットとの差分で追従（全再読込しない）。
    window.__TAURI__.event.listen('list_snapshot', (e) => {
      const p = e && e.payload;
      applyListSnapshot(p && p.images).catch(() => {});
    });
    // サムネイル表示設定の変更に追従（フォルダー/書庫のサムネイル ON/OFF）。
    window.__TAURI__.event.listen('view_settings_changed', (e) => applyThumbSettings(e && e.payload));
  }
  // 初期化直後にこのタブのフォルダのタグを取得（folder_changed をリスナー登録前に
  // 取り逃しても、ここで現在フォルダ分を読み込んで整合させる。タブごと詳細インスタンス用）。
  loadTagsForDirectory().catch(() => {});
})();
