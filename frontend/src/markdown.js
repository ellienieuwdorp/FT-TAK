// A small, dependency-free Markdown → HTML renderer, enough for the project's
// docs: headings, fenced code, tables, lists, blockquotes, rules, and inline
// bold/italic/code/links. All text is HTML-escaped before any tags are added, so
// the output is safe to inject even though the docs are trusted + admin-only.

function escapeHtml(s) {
  return s
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

// Inline spans. Escape first, then apply markdown tokens (none are produced by
// escaping, so order is safe). Code spans are applied first and their content is
// already escaped.
function inline(s) {
  let t = escapeHtml(s);
  t = t.replace(/`([^`]+)`/g, (_, c) => `<code>${c}</code>`);
  t = t.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  // Images: ![alt](src). The server rewrites doc-local screenshot refs to the
  // same-origin /api/manual/asset route; only http(s) and / srcs are allowed so
  // a doc can never load a data:/javascript: or off-origin tracking URL. Must
  // run before links so the ![..](..) isn't half-matched as a link.
  t = t.replace(/!\[([^\]]*)\]\(([^)]+)\)/g, (_, alt, src) => {
    const s = src.trim();
    if (!/^(https?:|\/)/i.test(s)) return '';
    return `<img src="${s.replace(/"/g, '%22')}" alt="${alt}" loading="lazy" class="ftdoc-img" />`;
  });
  t = t.replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_, text, href) => {
    const h = href.trim();
    // doc:<id> — an in-portal link to another shipped doc (the server rewrites
    // relative .md links to this). The reader intercepts [data-doc] clicks.
    if (/^doc:/i.test(h)) {
      const id = h.slice(4).replace(/[^a-z0-9-]/gi, '');
      return `<a href="#" data-doc="${id}">${text}</a>`;
    }
    // Only allow http(s), mailto, and relative links — neutralise javascript:,
    // data:, vbscript: and the like so a link can never execute script even if
    // doc content ever becomes user-editable.
    const safe = /^(https?:|mailto:|\/|#|\.{0,2}\/)/i.test(h) ? h.replace(/"/g, '%22') : '#';
    return `<a href="${safe}" target="_blank" rel="noreferrer">${text}</a>`;
  });
  t = t.replace(/(^|[^*])\*([^*]+)\*(?!\*)/g, '$1<em>$2</em>');
  t = t.replace(/(^|[^_])_([^_]+)_(?!_)/g, '$1<em>$2</em>');
  return t;
}

function tableRow(line) {
  // Split on | but ignore the leading/trailing delimiters.
  return line.trim().replace(/^\||\|$/g, '').split('|').map((c) => c.trim());
}

export function renderMarkdown(md) {
  const lines = (md || '').replace(/\r\n/g, '\n').split('\n');
  const out = [];
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];

    // Fenced code block.
    const fence = line.match(/^```(.*)$/);
    if (fence) {
      const body = [];
      i++;
      while (i < lines.length && !/^```\s*$/.test(lines[i])) {
        body.push(lines[i]);
        i++;
      }
      i++; // closing fence
      out.push(`<pre><code>${escapeHtml(body.join('\n'))}</code></pre>`);
      continue;
    }

    // Heading.
    const h = line.match(/^(#{1,6})\s+(.*)$/);
    if (h) {
      const n = h[1].length;
      out.push(`<h${n}>${inline(h[2])}</h${n}>`);
      i++;
      continue;
    }

    // Horizontal rule.
    if (/^(-{3,}|\*{3,}|_{3,})\s*$/.test(line)) {
      out.push('<hr/>');
      i++;
      continue;
    }

    // Table: a pipe row followed by a |---|---| separator.
    if (/^\s*\|.*\|\s*$/.test(line) && i + 1 < lines.length && /^\s*\|[\s:|-]+\|\s*$/.test(lines[i + 1])) {
      const head = tableRow(line);
      i += 2; // header + separator
      const rows = [];
      while (i < lines.length && /^\s*\|.*\|\s*$/.test(lines[i])) {
        rows.push(tableRow(lines[i]));
        i++;
      }
      const thead = `<thead><tr>${head.map((c) => `<th>${inline(c)}</th>`).join('')}</tr></thead>`;
      const tbody = `<tbody>${rows.map((r) => `<tr>${r.map((c) => `<td>${inline(c)}</td>`).join('')}</tr>`).join('')}</tbody>`;
      out.push(`<table>${thead}${tbody}</table>`);
      continue;
    }

    // Blockquote (consecutive > lines).
    if (/^>\s?/.test(line)) {
      const body = [];
      while (i < lines.length && /^>\s?/.test(lines[i])) {
        body.push(lines[i].replace(/^>\s?/, ''));
        i++;
      }
      out.push(`<blockquote>${inline(body.join(' '))}</blockquote>`);
      continue;
    }

    // Lists (one level; ordered vs unordered by the first marker).
    const li = line.match(/^(\s*)([-*+]|\d+\.)\s+(.*)$/);
    if (li) {
      const ordered = /\d+\./.test(li[2]);
      const items = [];
      while (i < lines.length) {
        const m = lines[i].match(/^(\s*)([-*+]|\d+\.)\s+(.*)$/);
        if (!m) break;
        items.push(`<li>${inline(m[3])}</li>`);
        i++;
      }
      out.push(ordered ? `<ol>${items.join('')}</ol>` : `<ul>${items.join('')}</ul>`);
      continue;
    }

    // Blank line.
    if (/^\s*$/.test(line)) {
      i++;
      continue;
    }

    // Paragraph: gather consecutive non-structural lines.
    const para = [];
    while (
      i < lines.length &&
      !/^\s*$/.test(lines[i]) &&
      !/^```/.test(lines[i]) &&
      !/^#{1,6}\s/.test(lines[i]) &&
      !/^>\s?/.test(lines[i]) &&
      !/^(\s*)([-*+]|\d+\.)\s+/.test(lines[i]) &&
      !/^(-{3,}|\*{3,}|_{3,})\s*$/.test(lines[i])
    ) {
      para.push(lines[i]);
      i++;
    }
    out.push(`<p>${inline(para.join(' '))}</p>`);
  }

  return out.join('\n');
}
