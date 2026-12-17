'use strict';
// Abas de banco de dados (MySQL/MariaDB, PostgreSQL, SQL Server, SQLite): editor SQL (Monaco), resultados em grade e as confirmações de segurança.
// Quem conecta, executa e decide o que é perigoso é o programa (DbService); a página só mostra e pede.

const DB_ICON = '<svg viewBox="0 0 16 16"><ellipse cx="8" cy="3.6" rx="5.2" ry="2.1"/><path d="M2.8 3.6v8.8c0 1.2 2.3 2.1 5.2 2.1s5.2-.9 5.2-2.1V3.6M2.8 8c0 1.2 2.3 2.1 5.2 2.1s5.2-.9 5.2-2.1"/></svg>';
const DB_NUMERIC = /INT|DECIMAL|NUMERIC|FLOAT|DOUBLE|REAL|BIT|YEAR/i;
const DB_ROW = 26;
const dbModels = new Map(); // modelo do Monaco (uri) -> aba, para o autocompletar saber de qual banco é
let dbCompletionReady = false;

/** Grade de resultados: só as linhas visíveis existem na página, então 100 mil linhas rolam leve. */
class DbGrid {
  constructor(host, onCopy) {
    this.host = host;
    this.onCopy = onCopy;
    this.columns = [];
    this.rows = [];
    this.view = [];
    this.sort = null;
    this.filter = '';
    this.sel = null;
    this.first = -1;
    this.edit = null; // de que tabela vieram as colunas (null = resultado só de leitura)
    this.edits = new Map(); // "linha:coluna" -> valor novo (null = NULL)
    this.scroller = el('div', 'db-grid');
    this.scroller.tabIndex = 0;
    this.table = el('table', 'db-table');
    this.scroller.appendChild(this.table);
    host.appendChild(this.scroller);
    this.scroller.addEventListener('scroll', () => this.queue());
    this.scroller.addEventListener('keydown', (e) => this.key(e));
    this.observer = new ResizeObserver(() => this.queue(true));
    this.observer.observe(this.scroller);
  }

  set(columns, rows, edit, edits) {
    this.closeEditor(false);
    this.hidden = null;
    this.columns = columns;
    this.rows = rows;
    this.edit = edit || null;
    this.edits = edits || new Map();
    this.added = (arguments[4] && arguments[4].added) || new Set(); // linhas novas, ainda não gravadas
    this.removed = (arguments[4] && arguments[4].removed) || new Set(); // linhas marcadas para excluir
    this.sort = null;
    this.sel = null;
    this.numeric = columns.map((c) => DB_NUMERIC.test(c.type || ''));
    this.widths = columns.map((c, i) => {
      let chars = c.name.length + 3;
      for (let r = 0; r < Math.min(rows.length, 200); r++) {
        const v = rows[r][i];
        chars = Math.max(chars, v === null ? 4 : Math.min(v.length, 60));
      }
      return Math.round(Math.min(Math.max(chars, 5), 60) * 7.4 + 22);
    });
    this.apply();
    this.scroller.scrollTop = 0;
    this.scroller.scrollLeft = 0;
  }

  setFilter(text) {
    this.filter = text.trim().toLowerCase();
    this.apply();
  }

  /** Recalcula as linhas à mostra (filtro e ordem) e redesenha. */
  apply() {
    let view = this.rows.map((_, i) => i);
    if (this.hidden && this.hidden.size) view = view.filter((i) => !this.hidden.has(i));
    if (this.filter) {
      const needle = this.filter;
      view = view.filter((i) => this.added.has(i) || this.rows[i].some((v) => v !== null && v.toLowerCase().includes(needle)));
    }
    if (this.sort) {
      const { column, descending } = this.sort;
      const numeric = this.numeric[column];
      view.sort((a, b) => {
        const x = this.rows[a][column];
        const y = this.rows[b][column];
        if (x === null || y === null) return x === y ? a - b : x === null ? 1 : -1; // NULL sempre por último
        const order = numeric ? Number(x) - Number(y) : x.localeCompare(y, 'pt-BR', { numeric: true });
        return (descending ? -order : order) || a - b;
      });
    }
    this.view = view;
    this.buildHead();
    this.first = -1;
    this.draw();
  }

  buildHead() {
    this.table.textContent = '';
    const group = el('colgroup');
    const width = 54 + this.widths.reduce((a, b) => a + b, 0);
    this.table.style.width = width + 'px';
    const corner = el('col');
    corner.style.width = '54px';
    group.appendChild(corner);
    for (const w of this.widths) {
      const col = el('col');
      col.style.width = w + 'px';
      group.appendChild(col);
    }
    const head = el('thead');
    const row = el('tr');
    row.appendChild(el('th', 'db-corner'));
    this.columns.forEach((c, i) => {
      const th = el('th');
      const name = el('span', 'db-col-name');
      name.textContent = c.name;
      const type = el('span', 'db-col-type');
      type.textContent = this.sort && this.sort.column === i ? (this.sort.descending ? '▼' : '▲') : (c.type || '').toLowerCase();
      th.append(name, type);
      th.title = `${c.name} (${c.type || '?'}) — clique para ordenar`;
      th.addEventListener('click', () => {
        this.sort = !this.sort || this.sort.column !== i ? { column: i, descending: false } : this.sort.descending ? null : { column: i, descending: true };
        this.apply();
      });
      row.appendChild(th);
    });
    head.appendChild(row);
    this.body = el('tbody');
    this.table.append(group, head, this.body);
    this.body.addEventListener('mousedown', (e) => {
      const cell = e.target.closest('td[data-c]');
      if (!cell) return;
      this.sel = { row: Number(cell.parentElement.dataset.r), column: Number(cell.dataset.c) };
      this.first = -1;
      this.draw();
      if (this.onSelect) this.onSelect();
    });
    this.body.addEventListener('dblclick', (e) => {
      const cell = e.target.closest('td[data-c]');
      if (!cell) return;
      const row = Number(cell.parentElement.dataset.r);
      const column = Number(cell.dataset.c);
      if (this.canEdit(column)) this.startEdit(row, column);
      else if (this.onOpen) this.onOpen(this.columns[column].name, this.value(row, column));
    });
  }

  /** O valor à mostra: o editado (ainda não gravado), se houver, ou o que veio do banco. */
  value(row, column) {
    const key = row + ':' + column;
    return this.edits.has(key) ? this.edits.get(key) : this.rows[row][column];
  }

  /** Linha nova no fim da grade (os valores entram como edições; o que ficar vazio usa o padrão da tabela). */
  addRow() {
    if (!this.edit) return;
    const index = this.rows.length;
    this.rows.push(this.columns.map(() => null));
    this.added.add(index);
    this.apply();
    this.sel = { row: index, column: Math.max(0, this.columns.findIndex((_, c) => this.canEdit(c))) };
    this.scroller.scrollTop = this.view.length * DB_ROW;
    this.first = -1;
    this.draw();
    if (this.onEdit) this.onEdit();
  }

  /** Marca (ou desmarca) a linha selecionada para exclusão; linha nova ainda não gravada some na hora. */
  toggleRemove() {
    if (!this.edit || !this.sel) return;
    const row = this.sel.row;
    if (this.added.has(row)) {
      this.added.delete(row);
      for (const key of [...this.edits.keys()]) if (key.startsWith(row + ':')) this.edits.delete(key);
      this.hidden = this.hidden || new Set();
      this.hidden.add(row);
      this.sel = null;
      this.apply();
    } else {
      if (this.removed.has(row)) this.removed.delete(row);
      else this.removed.add(row);
      this.first = -1;
      this.draw();
    }
    if (this.onEdit) this.onEdit();
  }

  canEdit(column) {
    return !!(this.edit && this.edit.columns[column] && !/BLOB|BINARY|GEOMETRY/i.test(this.columns[column].type || ''));
  }

  setEdit(row, column, value) {
    const key = row + ':' + column;
    if (value === this.rows[row][column]) this.edits.delete(key);
    else this.edits.set(key, value);
    this.first = -1;
    this.draw();
    if (this.onEdit) this.onEdit();
  }

  startEdit(row, column) {
    this.closeEditor(true);
    const cell = this.body.querySelector(`tr[data-r="${row}"] td[data-c="${column}"]`);
    if (!cell || !this.canEdit(column)) return;
    const box = cell.getBoundingClientRect();
    const host = this.scroller.getBoundingClientRect();
    const input = el('input', 'db-cell-input');
    input.spellcheck = false;
    input.value = this.value(row, column) ?? '';
    input.placeholder = this.value(row, column) === null ? 'NULL' : '';
    input.style.left = box.left - host.left + this.scroller.scrollLeft + 'px';
    input.style.top = box.top - host.top + this.scroller.scrollTop + 'px';
    input.style.width = Math.max(box.width, 120) + 'px';
    input.style.height = box.height + 'px';
    const before = this.value(row, column);
    this.editor = { input, row, column, before };
    input.addEventListener('keydown', (e) => {
      e.stopPropagation();
      if (e.key === 'Enter') {
        e.preventDefault();
        this.closeEditor(true);
        this.scroller.focus();
      } else if (e.key === 'Escape') {
        e.preventDefault();
        this.closeEditor(false);
        this.scroller.focus();
      }
    });
    input.addEventListener('blur', () => this.closeEditor(true));
    this.scroller.appendChild(input);
    input.focus();
    input.select();
  }

  closeEditor(commit) {
    const editor = this.editor;
    if (!editor) return;
    this.editor = null;
    const text = editor.input.value;
    editor.input.remove();
    // Campo que era NULL e ficou vazio continua NULL (vazio e NULL são coisas diferentes no banco).
    if (commit && !(editor.before === null && text === '') && text !== editor.before) this.setEdit(editor.row, editor.column, text);
  }

  queue(force) {
    if (force) this.first = -1;
    if (this.queued) return;
    this.queued = true;
    requestAnimationFrame(() => {
      this.queued = false;
      this.draw();
    });
  }

  draw() {
    if (!this.body) return;
    const total = this.view.length;
    const visible = Math.ceil((this.scroller.clientHeight || 400) / DB_ROW) + 1;
    const first = Math.max(0, Math.floor(this.scroller.scrollTop / DB_ROW) - 12);
    const last = Math.min(total, first + visible + 24);
    if (first === this.first && last === this.last) return;
    this.first = first;
    this.last = last;
    const fragment = document.createDocumentFragment();
    const spacer = (height) => {
      const tr = el('tr', 'db-spacer');
      const td = el('td');
      td.colSpan = this.columns.length + 1;
      td.style.height = height + 'px';
      tr.appendChild(td);
      return tr;
    };
    if (first > 0) fragment.appendChild(spacer(first * DB_ROW));
    for (let v = first; v < last; v++) {
      const index = this.view[v];
      const data = this.rows[index];
      const tr = el('tr');
      tr.dataset.r = index;
      if (this.added.has(index)) tr.className = 'db-added';
      else if (this.removed.has(index)) tr.className = 'db-removed';
      const number = el('td', 'db-num');
      number.textContent = this.added.has(index) ? '+' : this.removed.has(index) ? '−' : v + 1;
      tr.appendChild(number);
      for (let c = 0; c < data.length; c++) {
        const td = el('td');
        td.dataset.c = c;
        const value = this.value(index, c);
        if (this.edits.has(index + ':' + c)) td.classList.add('db-edited');
        if (value === null) {
          td.classList.add('db-null');
          td.textContent = 'NULL';
        } else {
          if (this.numeric[c]) td.classList.add('db-right');
          td.textContent = value.length > 300 ? value.slice(0, 300) + '…' : value;
        }
        if (this.sel && this.sel.row === index && this.sel.column === c) td.classList.add('sel');
        tr.appendChild(td);
      }
      fragment.appendChild(tr);
    }
    if (last < total) fragment.appendChild(spacer((total - last) * DB_ROW));
    this.body.replaceChildren(fragment);
  }

  key(e) {
    if (!this.sel) return;
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'c' && !String(getSelection())) {
      e.preventDefault();
      this.onCopy(this.value(this.sel.row, this.sel.column) ?? 'NULL');
      return;
    }
    if (e.altKey && e.key === 'Insert') {
      e.preventDefault();
      this.addRow();
      return;
    }
    if (e.altKey && e.key === 'Delete') {
      e.preventDefault();
      this.toggleRemove();
      return;
    }
    if (e.key === 'F2' || e.key === 'Enter') {
      e.preventDefault();
      if (this.canEdit(this.sel.column)) this.startEdit(this.sel.row, this.sel.column);
      else if (this.onOpen) this.onOpen(this.columns[this.sel.column].name, this.value(this.sel.row, this.sel.column));
      return;
    }
    if (e.key === 'Delete' && this.canEdit(this.sel.column)) {
      e.preventDefault();
      this.setEdit(this.sel.row, this.sel.column, null); // Delete = NULL
      return;
    }
    if (e.key === 'F4' && this.onOpen) {
      e.preventDefault();
      this.onOpen(this.columns[this.sel.column].name, this.value(this.sel.row, this.sel.column));
      return;
    }
    if (e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey && this.canEdit(this.sel.column)) {
      this.startEdit(this.sel.row, this.sel.column); // digitar em cima da célula já começa a editar
      if (this.editor) this.editor.input.value = '';
      return;
    }
    const position = this.view.indexOf(this.sel.row);
    const move = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] }[e.key];
    if (!move || position < 0) return;
    e.preventDefault();
    const row = Math.min(Math.max(position + move[0], 0), this.view.length - 1);
    const column = Math.min(Math.max(this.sel.column + move[1], 0), this.columns.length - 1);
    this.sel = { row: this.view[row], column };
    if (row * DB_ROW < this.scroller.scrollTop) this.scroller.scrollTop = row * DB_ROW;
    else if ((row + 2) * DB_ROW + 30 > this.scroller.scrollTop + this.scroller.clientHeight) this.scroller.scrollTop = (row + 2) * DB_ROW + 30 - this.scroller.clientHeight;
    this.first = -1;
    this.draw();
    if (this.onSelect) this.onSelect();
  }

  /** O que está à mostra (com filtro e ordem), em CSV com ponto e vírgula, como o Excel em português espera. */
  csv() {
    const quote = (v) => (v === null ? '' : /[";\r\n]/.test(v) ? '"' + v.replace(/"/g, '""') + '"' : v);
    const lines = [this.columns.map((c) => quote(c.name)).join(';')];
    for (const i of this.view) lines.push(this.rows[i].map((_, c) => quote(this.value(i, c))).join(';'));
    return lines.join('\r\n') + '\r\n';
  }

  /** O que está à mostra como tabela de texto, para copiar e colar num chamado ou numa conversa. */
  text(limit) {
    const shown = this.view.slice(0, limit);
    const cell = (v) => (v === null ? 'NULL' : v.replace(/\r?\n/g, '\\n').replace(/\t/g, ' '));
    const widths = this.columns.map((c, i) => Math.min(60, Math.max(c.name.length, ...shown.map((r) => cell(this.value(r, i)).length))));
    const line = (values) => values.map((v, i) => (v.length > widths[i] ? v.slice(0, widths[i] - 1) + '…' : this.numeric[i] ? v.padStart(widths[i]) : v.padEnd(widths[i]))).join(' | ');
    const out = [line(this.columns.map((c) => c.name)), widths.map((w) => '-'.repeat(w)).join('-+-')];
    for (const r of shown) out.push(line(this.columns.map((_, i) => cell(this.value(r, i)))));
    if (this.view.length > shown.length) out.push(`… mais ${this.view.length - shown.length} linha(s): use Exportar CSV para todas`);
    return out.join('\n');
  }

  dispose() {
    this.observer.disconnect();
  }
}

class DbPane {
  constructor(info) {
    this.kind = 'db';
    this.id = info.id;
    this.title = info.title || info.host;
    this.host = info.host;
    this.engine = info.engine || 'MySql';
    this.language = info.language || 'mysql';
    this.space = info.space || 'banco';
    this.env = info.env || 'None';
    this.state = 'connecting';
    this.limit = info.limit || 200;
    this.tab = null;
    this.busy = false;
    this.manual = false;
    this.pending = 0;
    this.database = null;
    this.schema = { current: null, names: [], system: [], databases: {} };
    this.view = 'grid'; // grid | text | record
    this.results = [];
    this.log = [];
    this.runBase = 0;
    this.initialScript = info.script || '';

    this.el = el('div', 'pane db-pane env-' + this.env);
    this.el.dataset.id = this.id;
    Pane.prototype.buildHead.call(this);
    this.buildToolbar();
    this.editorHost = el('div', 'db-editor');
    this.splitter = el('div', 'db-splitter');
    this.buildResults();
    this.body = el('div', 'db-body');
    this.body.append(this.editorHost, this.splitter, this.resultsEl);
    this.overlay = el('div', 'db-overlay');
    this.el.append(this.toolbar, this.body, this.overlay);
    this.el.style.display = 'none';
    stage.appendChild(this.el);
    this.el.addEventListener('mousedown', () => setActivePane(this));
    this.el.addEventListener('keydown', (e) => {
      if (e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'KeyB') {
        e.preventDefault();
        e.stopPropagation();
        this.toggleSpaces();
      }
    }, true);
    this.bindSplitter();
    this.resizeObserver = new ResizeObserver(() => this.scheduleFit());
    this.resizeObserver.observe(this.editorHost);
    this.render('Conectando...');
    this.startEditor();
  }

  // ---------------------------------------------------------------- montagem

  buildToolbar() {
    const bar = el('div', 'rdp-toolbar db-toolbar');
    const b = (text, title, fn, cls) => {
      const button = el('button', 'rdp-btn' + (cls ? ' ' + cls : ''));
      button.textContent = text;
      button.title = title;
      button.addEventListener('click', (e) => {
        e.stopPropagation();
        fn();
      });
      return button;
    };
    // Seletor do banco (ou schema) ativo: troca sem escrever USE no script.
    this.spaceBtn = el('button', 'rdp-btn db-space');
    const icon = el('span', 'rdp-icon');
    icon.innerHTML = DB_ICON;
    this.spaceName = el('span', 'db-space-name');
    const chevron = el('span', 'db-space-chevron');
    chevron.innerHTML = '<svg viewBox="0 0 10 6"><path d="M1 1l4 4 4-4"/></svg>';
    this.spaceBtn.append(icon, this.spaceName, chevron);
    this.spaceBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      this.toggleSpaces();
    });
    this.runBtn = b('▶ Comando', 'Roda o comando onde está o cursor, ou o trecho selecionado (Ctrl+Enter)', () => this.run('statement'), 'db-run');
    this.scriptBtn = b('▶▶ Script', 'Roda o script inteiro, um comando depois do outro; para no primeiro erro (Alt+X)', () => this.run('script'));
    this.stopBtn = b('■ Parar', 'Interrompe o comando em andamento', () => send({ type: 'dbCancel', id: this.id }), 'db-stop');
    this.modeBtn = b('Auto', '', () => send({ type: 'dbMode', id: this.id, manual: !this.manual }), 'db-mode');
    this.commitBtn = b('Commit', 'Grava de vez as alterações da transação (COMMIT)', () => send({ type: 'dbCommit', id: this.id }), 'db-commit');
    this.rollbackBtn = b('Rollback', 'Desfaz as alterações da transação (ROLLBACK)', () => send({ type: 'dbRollback', id: this.id }), 'db-rollback');
    this.stateChip = el('span', 'rdp-chip');
    this.serverText = el('span', 'rdp-user');
    const gap = el('span', 'db-gap');
    bar.append(this.spaceBtn, el('span', 'db-sep'), this.runBtn, this.scriptBtn, this.stopBtn, el('span', 'db-sep'), this.modeBtn, this.commitBtn, this.rollbackBtn, gap, this.serverText, this.stateChip);
    this.toolbar = bar;
  }

  // ---------------------------------------------------------------- banco ativo

  toggleSpaces() {
    if (this.spaceMenu) this.closeSpaces(true);
    else this.openSpaces();
  }

  openSpaces() {
    if (this.state !== 'connected' || this.engine === 'Sqlite' || this.spaceMenu) return;
    const menu = el('div', 'db-space-menu');
    const input = el('input', 'db-space-filter');
    input.placeholder = `Filtrar ${this.space}s`;
    input.spellcheck = false;
    const list = el('div', 'db-space-list');
    menu.append(input, list);
    const box = this.spaceBtn.getBoundingClientRect();
    const host = this.el.getBoundingClientRect();
    menu.style.left = Math.round(box.left - host.left) + 'px';
    menu.style.top = Math.round(box.bottom - host.top + 4) + 'px';
    menu.style.maxHeight = Math.max(160, Math.round(host.bottom - box.bottom - 16)) + 'px';
    this.el.appendChild(menu);
    this.spaceMenu = menu;
    this.spaceFilter = input;
    this.spaceList = list;
    this.spaceActive = null;
    this.spaceBtn.classList.add('open');
    input.addEventListener('input', () => {
      this.spaceActive = null;
      this.renderSpaces();
    });
    menu.addEventListener('mousedown', (e) => e.stopPropagation());
    menu.addEventListener('keydown', (e) => {
      e.stopPropagation();
      const shown = this.spaceShown || [];
      const at = shown.indexOf(this.spaceActive);
      if (e.key === 'Escape') this.closeSpaces(true);
      else if (e.key === 'Enter') {
        if (this.spaceActive) this.useSpace(this.spaceActive);
      } else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        if (shown.length) {
          this.spaceActive = e.key === 'ArrowDown' ? shown[at < 0 ? 0 : (at + 1) % shown.length] : shown[at <= 0 ? shown.length - 1 : at - 1];
        }
        this.renderSpaces();
      } else if (e.key === 'Home' || e.key === 'End') {
        if (e.target === input && input.value) return;
        this.spaceActive = shown[e.key === 'Home' ? 0 : shown.length - 1] || null;
        this.renderSpaces();
      } else return;
      e.preventDefault();
    });
    this.spaceOutside = (e) => {
      if (!menu.contains(e.target) && !this.spaceBtn.contains(e.target)) this.closeSpaces(false);
    };
    this.spaceBlur = () => this.closeSpaces(false);
    document.addEventListener('mousedown', this.spaceOutside, true);
    window.addEventListener('blur', this.spaceBlur);
    this.renderSpaces();
    input.focus();
    send({ type: 'dbSpaces', id: this.id }); // a lista pode ter mudado no servidor desde a última leitura
  }

  closeSpaces(refocus) {
    if (!this.spaceMenu) return;
    document.removeEventListener('mousedown', this.spaceOutside, true);
    window.removeEventListener('blur', this.spaceBlur);
    this.spaceMenu.remove();
    this.spaceMenu = this.spaceFilter = this.spaceList = null;
    this.spaceBtn.classList.remove('open');
    if (refocus) this.focus();
  }

  renderSpaces() {
    if (!this.spaceMenu) return;
    const filter = this.spaceFilter.value.trim().toLowerCase();
    const system = new Set(this.schema.system || []);
    const byName = (a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' });
    const match = (name) => !filter || name.toLowerCase().includes(filter);
    const names = this.schema.names || [];
    const own = names.filter((n) => !system.has(n) && match(n)).sort(byName);
    const sys = names.filter((n) => system.has(n) && match(n)).sort(byName);
    this.spaceShown = own.concat(sys);
    if (!this.spaceActive || !this.spaceShown.includes(this.spaceActive)) {
      this.spaceActive = !filter && this.spaceShown.includes(this.database) ? this.database : this.spaceShown[0] || null;
    }
    const fragment = document.createDocumentFragment();
    const row = (name) => {
      const item = el('button', 'db-space-item' + (name === this.database ? ' current' : '') + (name === this.spaceActive ? ' active' : ''));
      item.tabIndex = -1;
      const check = el('span', 'db-space-check');
      check.textContent = name === this.database ? '✓' : '';
      const label = el('span', 'db-space-label');
      label.textContent = name;
      item.append(check, label);
      item.title = name;
      item.addEventListener('click', () => this.useSpace(name));
      item.addEventListener('mousemove', () => {
        if (this.spaceActive === name) return;
        this.spaceActive = name;
        for (const other of this.spaceList.querySelectorAll('.db-space-item.active')) other.classList.remove('active');
        item.classList.add('active');
      });
      fragment.appendChild(item);
    };
    own.forEach(row);
    if (sys.length) {
      const head = el('div', 'db-space-head');
      head.textContent = 'Sistema';
      fragment.appendChild(head);
      sys.forEach(row);
    }
    if (!this.spaceShown.length) {
      const empty = el('div', 'db-space-empty');
      empty.textContent = names.length ? `Nenhum ${this.space} com esse nome.` : 'Carregando…';
      fragment.appendChild(empty);
    }
    this.spaceList.replaceChildren(fragment);
    const active = this.spaceList.querySelector('.db-space-item.active');
    if (active) active.scrollIntoView({ block: 'nearest' });
  }

  useSpace(name) {
    this.closeSpaces(true);
    if (name && name !== this.database) send({ type: 'dbUse', id: this.id, name });
  }

  buildResults() {
    this.resultsEl = el('div', 'db-results');
    this.tabsEl = el('div', 'db-tabs');
    this.tools = el('div', 'db-tools');
    this.filterInput = el('input', 'db-filter');
    this.filterInput.placeholder = 'Filtrar linhas';
    this.filterInput.spellcheck = false;
    this.filterInput.addEventListener('input', () => {
      this.grid.setFilter(this.filterInput.value);
      this.renderStatus();
    });
    this.exportBtn = el('button', 'rdp-btn');
    this.exportBtn.textContent = 'Exportar CSV';
    this.exportBtn.title = 'Salva as linhas à mostra (com o filtro e a ordem atuais) num arquivo CSV';
    this.exportBtn.addEventListener('click', () => {
      const shown = this.results[this.active];
      if (shown) send({ type: 'dbExport', id: this.id, name: (this.database || 'resultado') + '.csv', text: this.grid.csv() });
    });
    this.viewButtons = {};
    const views = el('div', 'db-views');
    for (const [id, label, title] of [
      ['grid', 'Grade', 'Linhas e colunas, com edição de células'],
      ['text', 'Texto', 'O resultado como texto, pronto para copiar'],
      ['record', 'Registro', 'Uma linha por vez, com os campos na vertical'],
    ]) {
      const button = el('button', 'db-view');
      button.textContent = label;
      button.title = title;
      button.addEventListener('click', () => {
        this.view = id;
        this.renderResults();
      });
      this.viewButtons[id] = button;
      views.appendChild(button);
    }
    this.tools.append(views, this.filterInput, this.exportBtn);
    const top = el('div', 'db-results-top');
    top.append(this.tabsEl, this.tools);
    this.gridHost = el('div', 'db-grid-host');
    this.logEl = el('div', 'db-log');
    this.statusEl = el('div', 'db-status');
    this.textEl = el('pre', 'db-text');
    this.textEl.tabIndex = 0;
    this.recordEl = el('div', 'db-record');
    this.resultsEl.append(top, this.gridHost, this.textEl, this.recordEl, this.logEl, this.statusEl);
    this.grid = new DbGrid(this.gridHost, (text) => send({ type: 'copy', text }));
    this.grid.onOpen = (name, value) => this.showValue(name, value);
    this.grid.onEdit = () => this.renderStatus();
    this.grid.onSelect = () => {
      if (this.view === 'record') this.renderRecord();
      else this.renderStatus(); // o botão de excluir depende de haver linha selecionada
    };
    this.active = -1; // -1 = aba Saída
    this.renderResults();
  }

  bindSplitter() {
    this.splitter.addEventListener('mousedown', (e) => {
      e.preventDefault();
      const top = this.body.getBoundingClientRect().top;
      const total = this.body.clientHeight;
      const move = (ev) => {
        const height = Math.min(Math.max(ev.clientY - top, 80), total - 120);
        this.editorHost.style.flex = `0 0 ${height}px`;
      };
      const up = () => {
        removeEventListener('mousemove', move);
        removeEventListener('mouseup', up);
        document.body.classList.remove('db-resizing');
      };
      document.body.classList.add('db-resizing');
      addEventListener('mousemove', move);
      addEventListener('mouseup', up);
    });
  }

  async startEditor() {
    let monaco;
    try {
      monaco = await loadMonaco();
    } catch (err) {
      this.editorHost.textContent = 'O editor não carregou: ' + (err && err.message ? err.message : err);
      return;
    }
    if (this.disposed) return;
    registerDbCompletion(monaco);
    this.monaco = monaco;
    this.model = monaco.editor.createModel(this.initialScript, this.language);
    dbModels.set(this.model.uri.toString(), this);
    this.editor = monaco.editor.create(this.editorHost, {
      model: this.model,
      theme: 'rootdock',
      fontFamily: settings.fontFamily,
      fontSize: settings.fontSize,
      lineHeight: Math.round(settings.fontSize * 1.5),
      automaticLayout: false,
      minimap: { enabled: false },
      scrollBeyondLastLine: false,
      renderWhitespace: 'selection',
      smoothScrolling: true,
      wordBasedSuggestions: 'off', // as sugestões vêm da estrutura do banco, não das palavras do script
      quickSuggestions: { other: true, comments: false, strings: false },
      suggestOnTriggerCharacters: true,
      suggest: { showWords: false, preview: false, filterGraceful: true },
      padding: { top: 8 },
      fixedOverflowWidgets: true,
    });
    const { KeyMod, KeyCode } = monaco;
    this.editor.addCommand(KeyMod.CtrlCmd | KeyCode.Enter, () => this.run('statement'));
    this.editor.addCommand(KeyMod.Alt | KeyCode.KeyX, () => this.run('script'));
    this.editor.addCommand(KeyMod.CtrlCmd | KeyMod.Shift | KeyCode.Enter, () => this.run('script'));
    this.model.onDidChangeContent(() => {
      clearTimeout(this.saveTimer);
      this.saveTimer = setTimeout(() => this.saveScript(), 700);
    });
    this.fitNow();
    if (activeTab && activeTab === this.tab) this.focus();
  }

  saveScript() {
    clearTimeout(this.saveTimer);
    if (this.model && !this.disposed) send({ type: 'dbScript', id: this.id, text: this.model.getValue() });
  }

  // ---------------------------------------------------------------- rodar

  run(mode) {
    if (this.busy || this.state !== 'connected' || !this.editor) return;
    const selection = this.editor.getSelection();
    this.saveScript();
    if (selection && !selection.isEmpty()) {
      this.runBase = this.model.getOffsetAt(selection.getStartPosition());
      send({ type: 'dbRun', id: this.id, text: this.model.getValueInRange(selection), limit: this.limit });
    } else if (mode === 'statement') {
      this.runBase = 0;
      send({ type: 'dbRun', id: this.id, text: this.model.getValue(), offset: this.model.getOffsetAt(this.editor.getPosition()), limit: this.limit });
    } else {
      this.runBase = 0;
      send({ type: 'dbRun', id: this.id, text: this.model.getValue(), limit: this.limit });
    }
  }

  onBusy(msg) {
    this.busy = msg.busy;
    if (msg.busy) {
      this.detached = !!msg.detached; // rodou por fora do editor (árvore lateral, assistente): o cursor do script não se mexe
      this.resultSource = msg.source || null;
      this.results = [];
      this.log = [];
      this.active = -1;
      this.since = Date.now();
      this.filterInput.value = '';
      this.grid.filter = '';
      this.editMessage = this.pendingNote || null;
      this.pendingNote = null;
    } else {
      // Terminou: abre o primeiro resultado com linhas; com erro, fica na Saída, onde o erro está.
      const failed = this.log.some((entry) => entry.error);
      const first = this.results.findIndex((r) => r);
      this.active = failed || first < 0 ? -1 : first;
    }
    this.render();
    this.renderResults();
  }

  onResult(msg) {
    if (msg.columns && msg.columns.length === 0) msg.columns = null; // USE, UPDATE...: não há grade a mostrar
    this.log.push(msg);
    if (msg.columns) this.results.push(msg);
    if (msg.error && this.editor && msg.start !== undefined && !this.detached) {
      // Leva o cursor ao comando que falhou.
      const from = this.model.getPositionAt(this.runBase + msg.start);
      const to = this.model.getPositionAt(this.runBase + msg.end);
      this.editor.setSelection(new this.monaco.Selection(from.lineNumber, from.column, to.lineNumber, to.column));
      this.editor.revealRangeInCenterIfOutsideViewport(new this.monaco.Range(from.lineNumber, from.column, to.lineNumber, to.column));
    }
    this.renderResults();
  }

  onState(msg) {
    this.state = msg.state;
    this.manual = !!msg.manual;
    this.pending = msg.pending || 0;
    this.database = msg.database || null;
    this.schema.current = this.database; // o autocompletar acompanha a troca na hora, sem reler a estrutura
    if (msg.state !== 'connected') this.closeSpaces(false);
    this.server = msg.server || '';
    this.user = msg.user || '';
    this.tunnel = !!msg.tunnel;
    this.render(msg.message);
    if (this.tab) this.tab.renderHeader();
  }

  onConfirm(msg) {
    const card = el('div', 'db-card db-confirm' + (msg.production ? ' prod' : ''));
    const title = el('div', 'db-card-title');
    title.textContent = msg.production ? 'Confirmar em PRODUÇÃO' : 'Confirmar comando';
    const reason = el('div', 'db-card-reason');
    reason.textContent = msg.reason + '.';
    const sql = el('pre', 'db-card-sql');
    sql.textContent = msg.sql.length > 1500 ? msg.sql.slice(0, 1500) + '\n…' : msg.sql;
    const buttons = el('div', 'db-card-buttons');
    const cancel = el('button', 'rdp-btn');
    cancel.textContent = 'Cancelar';
    const ok = el('button', 'rdp-btn db-danger');
    ok.textContent = 'Executar mesmo assim';
    const answer = (value) => {
      this.overlay.textContent = '';
      this.overlay.classList.remove('show', 'modal');
      send({ type: 'dbConfirmAnswer', id: this.id, token: msg.token, ok: value });
      this.focus();
    };
    cancel.addEventListener('click', () => answer(false));
    ok.addEventListener('click', () => answer(true));
    card.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') answer(false);
    });
    buttons.append(cancel, ok);
    card.append(title, reason, sql, buttons);
    this.overlay.replaceChildren(card);
    this.overlay.classList.add('show', 'modal');
    cancel.focus(); // Enter sem pensar cancela, não executa
  }

  insert(text, run) {
    if (!this.editor) {
      this.initialScript += (this.initialScript ? '\n\n' : '') + text;
      return;
    }
    const last = this.model.getLineCount();
    const column = this.model.getLineMaxColumn(last);
    const prefix = this.model.getValue().trim() ? '\n\n' : '';
    this.editor.executeEdits('rootdock', [{ range: new this.monaco.Range(last, column, last, column), text: prefix + text + '\n' }]);
    const line = this.model.getLineCount() - 1;
    this.editor.setPosition({ lineNumber: line, column: this.model.getLineMaxColumn(line) });
    this.editor.revealLineInCenter(line);
    this.focus();
    if (run) this.run('statement');
  }

  /** O que o botão de salvar da barra das abas oferece numa aba de banco. */
  exportMenuItems() {
    const shown = this.results[this.active] || null;
    const base = (shown && shown.edit ? shown.edit.table : this.database) || 'resultado';
    const script = this.model ? this.model.getValue() : '';
    const save = (name, text) => send({ type: 'dbExport', id: this.id, name, text });
    const json = () => JSON.stringify(this.grid.view.map((r) => Object.fromEntries(this.grid.columns.map((c, i) => [c.name, this.grid.value(r, i)]))), null, 2);
    return [
      { label: 'Salvar o resultado como CSV', hint: 'abre no Excel', run: () => save(base + '.csv', this.grid.csv()), disabled: !shown },
      { label: 'Salvar o resultado como texto (.txt)', hint: 'tabela alinhada', run: () => save(base + '.txt', this.grid.text(100000)), disabled: !shown },
      { label: 'Salvar o resultado como JSON', hint: 'uma lista de objetos', run: () => save(base + '.json', json()), disabled: !shown },
      { label: 'Salvar o script (.sql)', hint: 'o que está no editor', run: () => save((this.database || 'script') + '.sql', script), disabled: !script.trim() },
      'sep',
      { label: 'Copiar o resultado (texto)', hint: 'para colar num chamado', run: () => send({ type: 'copy', text: this.grid.text(2000) }), disabled: !shown },
      { label: 'Copiar o script', run: () => send({ type: 'copy', text: script }), disabled: !script.trim() },
    ];
  }

  /**
   * O que vai para o print bonito: com trecho selecionado no editor, só ele; com resultado na tela, o comando
   * e a tabela (as primeiras linhas, até a largura que cabe numa imagem); senão, o script visível.
   */
  snapModel() {
    const monaco = this.monaco;
    if (!monaco || !this.editor) return null;
    const selection = this.editor.getSelection();
    const shown = this.results[this.active] || null;
    if ((selection && !selection.isEmpty()) || !shown) return snapFromEditor(this);
    const lines = [];
    const temp = monaco.editor.createModel(shown.sql.trim(), this.language);
    try {
      for (let n = 1; n <= Math.min(temp.getLineCount(), 40); n++) {
        const doc = new DOMParser().parseFromString(`<div>${monaco.editor.colorizeModelLine(temp, n, 4)}</div>`, 'text/html');
        const runs = [];
        for (const span of doc.body.querySelectorAll('span[class]')) {
          if (span.querySelector('span')) continue;
          const text = span.textContent.replace(/\u00a0/g, ' ');
          if (text) runs.push({ text, ...snapTokenStyle(span.className) });
        }
        lines.push({ runs });
      }
    } finally {
      temp.dispose();
    }
    const css = getComputedStyle(document.documentElement);
    const accent = css.getPropertyValue('--accent').trim() || '#7aa2f7';
    const dim = css.getPropertyValue('--text-dim').trim() || '#8a93a6';
    const grid = this.grid;
    const rows = grid.view.slice(0, 30);
    const cell = (v) => (v === null ? 'NULL' : v.replace(/\r?\n/g, '\\n').replace(/\t/g, ' '));
    // Colunas até a largura que ainda fica legível numa imagem.
    const widths = [];
    let total = 0;
    for (let c = 0; c < grid.columns.length; c++) {
      const width = Math.min(36, Math.max(grid.columns[c].name.length, ...rows.map((r) => cell(grid.value(r, c)).length)));
      if (c > 0 && total + width + 3 > 150) break;
      widths.push(width);
      total += width + 3;
    }
    const cut = widths.length < grid.columns.length;
    const fit = (text, c) => (text.length > widths[c] ? text.slice(0, widths[c] - 1) + '…' : grid.numeric[c] ? text.padStart(widths[c]) : text.padEnd(widths[c]));
    const join = (cells) => cells.join('   ') + (cut ? '   …' : '');
    lines.push({ runs: [] });
    lines.push({ runs: [{ text: join(widths.map((_, c) => fit(grid.columns[c].name, c))), color: accent, bold: true }] });
    lines.push({ runs: [{ text: widths.map((w) => '─'.repeat(w)).join('───'), color: dim }] });
    for (const r of rows) {
      const runs = [];
      widths.forEach((_, c) => {
        const value = grid.value(r, c);
        runs.push({ text: fit(cell(value), c) + (c < widths.length - 1 || cut ? '   ' : ''), ...(value === null ? { color: dim, italic: true } : {}) });
      });
      if (cut) runs.push({ text: '…', color: dim });
      lines.push({ runs });
    }
    const more = grid.view.length - rows.length;
    const note = `${grid.view.length} linha(s)` + (more > 0 ? ` · mostrando as ${rows.length} primeiras` : '') + (cut ? ` · ${widths.length} de ${grid.columns.length} colunas` : '') + ` · ${shown.ms} ms`;
    lines.push({ runs: [] });
    lines.push({ runs: [{ text: note, color: dim, italic: true }] });
    const bgEl = this.editor.getDomNode() && this.editor.getDomNode().querySelector('.monaco-editor-background');
    return {
      kind: 'db',
      source: 'comando e resultado',
      title: (this.database ? this.database + ' · ' : '') + this.title,
      lines,
      background: bgEl ? getComputedStyle(bgEl).backgroundColor : '#11141a',
      foreground: snapTokenStyle('mtk1').color || '#d7dae0',
      fontFamily: settings.fontFamily,
    };
  }

  showValue(name, value) {
    const card = el('div', 'db-card db-value');
    const title = el('div', 'db-card-title');
    title.textContent = name;
    const text = el('pre', 'db-card-sql');
    let shown = value === null ? 'NULL' : value;
    if (value && /^[[{]/.test(value)) {
      try {
        shown = JSON.stringify(JSON.parse(value), null, 2);
      } catch {
        // não é JSON: mostra como veio
      }
    }
    text.textContent = shown;
    const buttons = el('div', 'db-card-buttons');
    const copy = el('button', 'rdp-btn');
    copy.textContent = 'Copiar';
    copy.addEventListener('click', () => send({ type: 'copy', text: value ?? 'NULL' }));
    const close = el('button', 'rdp-btn');
    close.textContent = 'Fechar';
    const done = () => {
      this.overlay.textContent = '';
      this.overlay.classList.remove('show', 'modal');
    };
    close.addEventListener('click', done);
    card.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') done();
    });
    buttons.append(copy, close);
    card.append(title, text, buttons);
    this.overlay.replaceChildren(card);
    this.overlay.classList.add('show', 'modal');
    close.focus();
  }

  // ---------------------------------------------------------------- desenho

  render(message) {
    const s = this.state;
    const connected = s === 'connected';
    this.el.classList.toggle('closed', s === 'closed');
    this.stateChip.textContent = connected ? (this.busy ? 'executando…' : 'conectado') : s === 'closed' ? 'desconectado' : 'conectando…';
    this.stateChip.className = 'rdp-chip ' + (connected ? 'connected' : s === 'closed' ? '' : 'connecting');
    this.serverText.textContent = connected ? `${this.engine === 'Sqlite' ? '' : this.user + '@'}${this.host}${this.tunnel ? ' (túnel SSH)' : ''} · ${this.server}` : this.host;
    const fixed = this.engine === 'Sqlite';
    this.spaceName.textContent = connected ? this.database || `escolher ${this.space}` : '—';
    this.spaceBtn.classList.toggle('none', connected && !this.database);
    this.spaceBtn.classList.toggle('fixed', fixed);
    this.spaceBtn.disabled = !connected || this.busy || fixed;
    this.spaceBtn.title = !connected ? ''
      : fixed ? 'Um arquivo SQLite tem um banco só.'
      : this.database ? `${this.space[0].toUpperCase()}${this.space.slice(1)} em uso: ${this.database}. Clique para trocar (Ctrl+Shift+B); não precisa escrever USE.`
      : `Nenhum ${this.space} em uso. Clique para escolher (Ctrl+Shift+B), ou use nomes completos (${this.space}.tabela).`;
    if (this.busy) this.closeSpaces(false);
    for (const button of [this.runBtn, this.scriptBtn, this.modeBtn]) button.disabled = !connected || this.busy;
    this.stopBtn.hidden = !this.busy;
    this.modeBtn.textContent = this.manual ? 'Manual' : 'Auto';
    this.modeBtn.classList.toggle('on', this.manual);
    this.modeBtn.title = this.manual
      ? 'Transação manual: nada é gravado de vez até o Commit. Clique para voltar ao modo Auto.'
      : 'Modo Auto: cada comando é gravado na hora. Clique para transação manual (Commit/Rollback).';
    this.commitBtn.hidden = this.rollbackBtn.hidden = !this.manual || !connected;
    this.commitBtn.disabled = this.rollbackBtn.disabled = this.busy;
    this.commitBtn.textContent = this.pending > 0 ? `Commit (${this.pending})` : 'Commit';
    this.commitBtn.classList.toggle('pending', this.pending > 0);
    this.rollbackBtn.classList.toggle('pending', this.pending > 0);
    if (this.overlay.classList.contains('modal')) return;
    if (connected) {
      this.overlay.classList.remove('show');
      this.overlay.textContent = '';
    } else {
      const card = el('div', 'db-card');
      const title = el('div', 'db-card-title');
      title.textContent = s === 'closed' ? 'Desconectado' : 'Conectando';
      const text = el('div', 'db-card-reason');
      text.textContent = message || (s === 'closed' ? 'A conexão com o banco foi encerrada.' : 'Conectando...');
      card.append(title, text);
      if (s === 'closed') {
        const buttons = el('div', 'db-card-buttons');
        const again = el('button', 'rdp-btn db-run');
        again.textContent = 'Reconectar';
        again.addEventListener('click', () => send({ type: 'dbReconnect', id: this.id }));
        buttons.appendChild(again);
        card.appendChild(buttons);
      }
      this.overlay.replaceChildren(card);
      this.overlay.classList.add('show');
    }
    this.renderHead();
  }

  renderResults() {
    this.tabsEl.textContent = '';
    const tab = (label, index, cls) => {
      const button = el('button', 'db-tab' + (this.active === index ? ' active' : '') + (cls ? ' ' + cls : ''));
      button.textContent = label;
      button.addEventListener('click', () => {
        this.active = index;
        this.renderResults();
      });
      this.tabsEl.appendChild(button);
    };
    tab('Saída', -1, this.log.some((entry) => entry.error) ? 'error' : '');
    this.results.forEach((result, i) => tab(this.results.length > 1 ? `Resultado ${i + 1}` : 'Resultado', i));
    const shown = this.results[this.active];
    this.gridHost.hidden = !shown || this.view !== 'grid';
    this.textEl.hidden = !shown || this.view !== 'text';
    this.recordEl.hidden = !shown || this.view !== 'record';
    this.logEl.hidden = !!shown;
    this.tools.hidden = !shown;
    for (const [id, button] of Object.entries(this.viewButtons)) button.classList.toggle('active', id === this.view);
    if (shown) {
      if (this.gridShown !== shown) {
        this.gridShown = shown;
        shown.edits = shown.edits || new Map();
        shown.added = shown.added || new Set();
        shown.removed = shown.removed || new Set();
        this.grid.set(shown.columns, shown.rows, shown.edit, shown.edits, shown);
      }
      if (this.view === 'grid') this.grid.queue(true);
      else if (this.view === 'text') this.textEl.textContent = this.grid.text(2000);
      else this.renderRecord();
    } else {
      this.renderLog();
    }
    this.renderStatus();
  }

  /** Registro: a linha selecionada na grade (ou a primeira), com um campo por linha. */
  renderRecord() {
    const grid = this.grid;
    this.recordEl.textContent = '';
    if (grid.view.length === 0) {
      const empty = el('div', 'db-hint');
      empty.textContent = 'Nenhuma linha.';
      this.recordEl.appendChild(empty);
      return;
    }
    let position = grid.sel ? grid.view.indexOf(grid.sel.row) : 0;
    if (position < 0) position = 0;
    const row = grid.view[position];
    const nav = el('div', 'db-record-nav');
    const go = (label, title, target) => {
      const button = el('button', 'rdp-btn');
      button.textContent = label;
      button.title = title;
      button.disabled = target < 0 || target >= grid.view.length;
      button.addEventListener('click', () => {
        grid.sel = { row: grid.view[target], column: grid.sel ? grid.sel.column : 0 };
        this.renderRecord();
      });
      return button;
    };
    const where = el('span', 'db-record-pos');
    where.textContent = `Linha ${position + 1} de ${grid.view.length}`;
    nav.append(go('◀', 'Linha anterior', position - 1), where, go('▶', 'Próxima linha', position + 1));
    const table = el('table', 'db-record-table');
    grid.columns.forEach((column, c) => {
      const tr = el('tr');
      const name = el('th');
      name.textContent = column.name;
      const type = el('span', 'db-col-type');
      type.textContent = (column.type || '').toLowerCase();
      name.appendChild(type);
      const cell = el('td');
      const value = grid.value(row, c);
      if (value === null) {
        cell.className = 'db-null';
        cell.textContent = 'NULL';
      } else cell.textContent = value;
      if (grid.edits.has(row + ':' + c)) cell.classList.add('db-edited');
      if (grid.canEdit(c)) {
        cell.title = 'Dois cliques para editar';
        cell.addEventListener('dblclick', () => {
          const input = el('input', 'db-record-input');
          input.spellcheck = false;
          input.value = value ?? '';
          input.placeholder = value === null ? 'NULL' : '';
          let done = false;
          const finish = (commit) => {
            if (done) return;
            done = true;
            if (commit && !(value === null && input.value === '') && input.value !== value) grid.setEdit(row, c, input.value);
            this.renderRecord();
          };
          input.addEventListener('keydown', (e) => {
            e.stopPropagation();
            if (e.key === 'Enter') finish(true);
            else if (e.key === 'Escape') finish(false);
          });
          input.addEventListener('blur', () => finish(true));
          cell.replaceChildren(input);
          input.focus();
          input.select();
        });
      }
      tr.append(name, cell);
      table.appendChild(tr);
    });
    this.recordEl.append(nav, table);
  }

  saveEdits() {
    const shown = this.results[this.active];
    if (!shown || !shown.edit || shown.edits.size + shown.added.size + shown.removed.size === 0 || this.busy || this.saving) return;
    const keysOf = (row) => {
      const keys = {};
      for (const k of shown.edit.keys) keys[shown.edit.columns[k]] = shown.rows[row][k];
      return keys;
    };
    const changes = [];
    const inserts = new Map();
    for (const row of shown.added) inserts.set(row, {});
    for (const [key, value] of shown.edits) {
      const [row, column] = key.split(':').map(Number);
      if (shown.removed.has(row)) continue; // a linha vai ser excluída: editar antes não faz sentido
      if (inserts.has(row)) inserts.get(row)[shown.edit.columns[column]] = value;
      else changes.push({ column: shown.edit.columns[column], value, old: shown.rows[row][column], keys: keysOf(row) });
    }
    this.saving = shown;
    this.renderStatus();
    send({
      type: 'dbEdit', id: this.id, token: String(Date.now()), database: shown.edit.database, table: shown.edit.table,
      changes, inserts: [...inserts.values()], deletes: [...shown.removed].map(keysOf),
    });
  }

  onEdited(msg) {
    const shown = this.saving;
    this.saving = null;
    if (shown && msg.ok) {
      // Gravado: o que era edição passa a ser o valor da linha.
      for (const [key, value] of shown.edits) {
        const [row, column] = key.split(':').map(Number);
        shown.rows[row][column] = value;
      }
      shown.edits.clear();
    }
    this.editMessage = msg.message ? { text: msg.message, error: !msg.ok } : null;
    if (shown && msg.ok && msg.refresh) {
      // Houve linha incluída ou excluída: busca de novo, para a grade mostrar o que o banco gravou (ids, padrões).
      const keep = this.editMessage;
      this.runBase = 0;
      send({ type: 'dbRun', id: this.id, text: shown.sql, offset: 0, limit: Math.max(this.limit, shown.rows.length) });
      this.pendingNote = keep;
      return;
    }
    this.grid.first = -1;
    this.grid.draw();
    this.renderResults();
  }

  renderLog() {
    this.logEl.textContent = '';
    if (this.log.length === 0) {
      const hint = el('div', 'db-hint');
      hint.textContent = this.busy
        ? 'Executando...'
        : 'Ctrl+Enter roda o comando onde está o cursor (ou o trecho selecionado). Alt+X roda o script inteiro. O resultado aparece aqui.';
      this.logEl.appendChild(hint);
      return;
    }
    for (const entry of this.log) {
      const row = el('div', 'db-log-row' + (entry.error ? ' error' : ''));
      const sql = el('div', 'db-log-sql');
      sql.textContent = entry.sql.replace(/\s+/g, ' ').slice(0, 400);
      const info = el('div', 'db-log-info');
      info.textContent = entry.error
        ? entry.error
        : entry.columns
          ? `${entry.rows.length} linha(s)${entry.truncated ? ' (há mais)' : ''} · ${entry.ms} ms`
          : `${entry.affected} linha(s) afetada(s) · ${entry.ms} ms`;
      row.append(sql, info);
      this.logEl.appendChild(row);
    }
  }

  renderStatus() {
    this.statusEl.textContent = '';
    const shown = this.results[this.active];
    const text = el('span');
    if (this.busy) text.textContent = 'Executando...';
    else if (shown) {
      const total = shown.rows.length;
      const visible = this.grid.view.length;
      text.textContent = (visible === total ? `${total} linha(s)` : `${visible} de ${total} linha(s)`) + ` · ${shown.ms} ms`;
    } else if (this.log.length) {
      const failed = this.log.filter((entry) => entry.error).length;
      text.textContent = `${this.log.length} comando(s)` + (failed ? ` · ${failed} com erro` : ' · sem erros');
    }
    this.statusEl.appendChild(text);
    if (shown && !this.busy) {
      const note = el('span', 'db-edit-note');
      if (shown.edit) {
        const add = el('button', 'db-row-btn');
        add.textContent = '+';
        add.title = 'Nova linha (Alt+Insert)';
        add.addEventListener('click', () => {
          this.view = 'grid';
          this.renderResults();
          this.grid.addRow();
        });
        const remove = el('button', 'db-row-btn');
        remove.textContent = '−';
        remove.title = 'Excluir a linha selecionada (Alt+Delete); clicar de novo desfaz a marcação';
        remove.disabled = !this.grid.sel;
        remove.addEventListener('click', () => this.grid.toggleRemove());
        this.statusEl.append(add, remove);
      }
      const cells = shown.edits ? [...shown.edits.keys()].filter((key) => !shown.added.has(Number(key.split(':')[0]))).length : 0;
      const added = shown.added ? shown.added.size : 0;
      const removed = shown.removed ? shown.removed.size : 0;
      const count = cells + added + removed;
      if (count > 0) {
        note.textContent = [cells ? `${cells} célula(s) alterada(s)` : '', added ? `${added} linha(s) nova(s)` : '', removed ? `${removed} linha(s) para excluir` : ''].filter(Boolean).join(', ') + ', ainda não gravado';
        note.classList.add('pending');
        const save = el('button', 'rdp-btn db-run');
        save.textContent = this.saving ? 'Gravando…' : 'Salvar';
        save.title = 'Grava as células alteradas na tabela ' + (shown.edit ? shown.edit.table : '');
        save.disabled = !!this.saving;
        save.addEventListener('click', () => this.saveEdits());
        const discard = el('button', 'rdp-btn');
        discard.textContent = 'Descartar';
        discard.disabled = !!this.saving;
        discard.addEventListener('click', () => {
          for (const row of shown.added) {
            this.grid.hidden = this.grid.hidden || new Set();
            this.grid.hidden.add(row);
          }
          shown.added.clear();
          shown.removed.clear();
          shown.edits.clear();
          this.grid.apply();
          this.editMessage = null;
          this.grid.first = -1;
          this.grid.draw();
          this.renderResults();
        });
        this.statusEl.append(note, save, discard);
        if (this.editMessage && this.editMessage.error) {
          const failed = el('span', 'db-edit-note error');
          failed.textContent = this.editMessage.text;
          failed.title = this.editMessage.text;
          this.statusEl.appendChild(failed);
        }
      } else if (this.editMessage) {
        note.textContent = this.editMessage.text;
        note.classList.toggle('error', this.editMessage.error);
        this.statusEl.appendChild(note);
      } else {
        note.textContent = shown.edit
          ? `Editável: ${shown.edit.table} (dois cliques ou F2 na célula; Delete = NULL)`
          : 'Somente leitura (para editar, o resultado precisa vir de uma tabela só e trazer a chave primária)';
        this.statusEl.appendChild(note);
      }
    }
    if (shown && shown.truncated && !this.busy) {
      const more = el('button', 'db-more');
      const next = Math.min(shown.rows.length * 10, 100000);
      more.textContent = `Há mais linhas: buscar até ${next.toLocaleString('pt-BR')}`;
      more.title = 'Roda o mesmo comando de novo com um limite maior';
      more.addEventListener('click', () => {
        this.runBase = 0;
        send({ type: 'dbRun', id: this.id, text: shown.sql, offset: 0, limit: next });
      });
      this.statusEl.appendChild(more);
    }
  }

  renderHead() {
    Pane.prototype.renderHead.call(this);
    if (!this.head) return;
    this.headInfo.textContent = this.state === 'connected' ? this.database || this.host : this.state === 'closed' ? 'desconectado' : 'conectando…';
  }

  displayTitle() {
    return this.title;
  }

  scheduleFit() {
    if (this.fitQueued) return;
    this.fitQueued = true;
    requestAnimationFrame(() => {
      this.fitQueued = false;
      this.fitNow();
    });
  }

  fitNow() {
    if (this.editor) this.editor.layout();
    this.grid.queue(true);
  }

  focus() {
    if (this.overlay.classList.contains('modal')) return;
    if (this.editor) this.editor.focus();
  }

  setFontSize() {
    if (this.editor) this.editor.updateOptions({ fontSize: settings.fontSize, lineHeight: Math.round(settings.fontSize * 1.5) });
  }

  dispose() {
    this.saveScript();
    this.closeSpaces(false);
    this.disposed = true;
    this.resizeObserver.disconnect();
    this.grid.dispose();
    if (this.model) dbModels.delete(this.model.uri.toString());
    if (this.editor) this.editor.dispose();
    if (this.model) this.model.dispose();
    send({ type: 'dbClosed', id: this.id });
    this.el.remove();
  }
}

const DB_KEYWORDS = ('SELECT FROM WHERE AND OR NOT IN IS NULL LIKE BETWEEN EXISTS AS DISTINCT JOIN INNER LEFT RIGHT OUTER CROSS ON USING GROUP BY ORDER HAVING LIMIT OFFSET ' +
  'ASC DESC UNION ALL INSERT INTO VALUES UPDATE SET DELETE REPLACE CREATE ALTER DROP TRUNCATE TABLE VIEW INDEX DATABASE COLUMN ADD MODIFY CHANGE RENAME PRIMARY KEY FOREIGN ' +
  'REFERENCES UNIQUE DEFAULT AUTO_INCREMENT CASE WHEN THEN ELSE END IF IFNULL COALESCE COUNT SUM AVG MIN MAX CONCAT GROUP_CONCAT SUBSTRING LENGTH LOWER UPPER TRIM ROUND ' +
  'NOW CURDATE DATE DATE_FORMAT DATE_ADD DATE_SUB DATEDIFF INTERVAL YEAR MONTH DAY CAST CONVERT SHOW DESCRIBE EXPLAIN USE START TRANSACTION COMMIT ROLLBACK SAVEPOINT BEGIN TOP ILIKE RETURNING ' +
  'TABLES DATABASES COLUMNS PROCESSLIST VARIABLES STATUS GRANTS TRUE FALSE WITH RECURSIVE OVER PARTITION ROW_NUMBER').split(' ');

/**
 * Autocompletar como o do DBeaver: depois de FROM/JOIN vêm tabelas e bancos; depois de "banco." as tabelas dele;
 * depois de "tabela." ou de um apelido, as colunas; no resto, as colunas das tabelas citadas no comando.
 * Um provedor só para todas as abas: o modelo diz de qual aba (e de qual banco) é.
 */
function registerDbCompletion(monaco) {
  if (dbCompletionReady) return;
  dbCompletionReady = true;
  const Kind = monaco.languages.CompletionItemKind;
  // Cada banco escreve nomes "difíceis" de um jeito: crases (MySQL), colchetes (SQL Server), aspas duplas (os outros).
  const wrap = (engine, name) => (engine === 'MySql' ? '`' + name.replace(/`/g, '``') + '`'
    : engine === 'SqlServer' ? '[' + name.replace(/]/g, ']]') + ']'
    : '"' + name.replace(/"/g, '""') + '"');
  const plain = (name) => name.replace(/[`"\[\]]/g, '');
  const NAME = '(?:`[^`]+`|"[^"]+"|\\[[^\\]]+\\]|[\\w$]+)';
  const provider = {
    triggerCharacters: ['.', '`', '"', '[', ' '],
    provideCompletionItems(model, position, context) {
      const pane = dbModels.get(model.uri.toString());
      if (!pane) return { suggestions: [] };
      // PostgreSQL passa para minúsculas o nome sem aspas: com maiúscula, só entre aspas.
      const simple = pane.engine === 'PostgreSql' ? /^[a-z_][a-z0-9_$]*$/ : /^[A-Za-z_][A-Za-z0-9_$]*$/;
      const quote = (name) => name.split('.').map((part) => (simple.test(part) ? part : wrap(pane.engine, part))).join('.');
      const schema = pane.schema;
      const tablesOf = (database) => schema.databases[database] || {};
      const current = tablesOf(schema.current);
      const word = model.getWordUntilPosition(position);
      const range = new monaco.Range(position.lineNumber, word.startColumn, position.lineNumber, word.endColumn);
      const offset = model.getOffsetAt(position);
      const text = model.getValue();
      // O comando em que o cursor está (entre os ponto e vírgulas mais próximos).
      const from = text.lastIndexOf(';', offset - 1) + 1;
      const until = text.indexOf(';', offset);
      const statement = text.slice(from, until < 0 ? text.length : until);
      const before = text.slice(from, offset - word.word.length);
      const suggestions = [];
      const add = (label, kind, detail, sort, insert) => suggestions.push({ label, kind, detail, insertText: insert || quote(label), range, sortText: sort + label.toLowerCase() });
      const addColumns = (table, columns, sort) => {
        for (const [name, type, key] of columns || []) add(name, key === 'PRI' ? Kind.Constant : Kind.Field, `${type}${key === 'PRI' ? ' · chave' : ''} · ${table}`, sort);
      };

      // Tabelas citadas no comando, com os apelidos: "FROM clientes c" -> c = clientes.
      const cited = new Map();
      const pattern = new RegExp(`\\b(?:from|join|update|into|table)\\s+(${NAME}(?:\\s*\\.\\s*${NAME}){0,2})(?:\\s+(?:as\\s+)?(${NAME}))?`, 'gi');
      const reserved = /^(where|on|set|left|right|inner|outer|cross|join|group|order|limit|using|values|select|having|union|as)$/i;
      let match;
      while ((match = pattern.exec(statement))) {
        const parts = match[1].split('.').map((part) => plain(part.trim()));
        const table = parts[parts.length - 1];
        // "banco.tabela", ou no SQL Server "schema.tabela" e "banco.schema.tabela" (a chave da lista é "schema.tabela").
        const columns = parts.length === 1 ? current[table]
          : tablesOf(parts[0])[parts.slice(1).join('.')] || tablesOf(parts[0])[table] || current[parts.slice(-2).join('.')] || (parts[parts.length - 2] === 'dbo' ? current[table] : undefined);
        if (!columns) continue;
        cited.set(table, columns);
        if (match[2] && !reserved.test(match[2])) cited.set(plain(match[2]), columns);
      }

      const dotted = new RegExp(`(${NAME}(?:\\s*\\.\\s*${NAME})?)\\s*\\.\\s*[\`"\\[]?$`).exec(before);
      if (dotted) {
        const parts = dotted[1].split('.').map((part) => plain(part.trim()));
        if (parts.length === 2) addColumns(parts[1], tablesOf(parts[0])[parts[1]] || current[parts.join('.')], '0'); // banco.tabela. (ou schema.tabela.)
        else if (schema.databases[parts[0]] && !cited.has(parts[0]) && !current[parts[0]]) {
          for (const table of Object.keys(tablesOf(parts[0]))) add(table, Kind.Struct, 'tabela · ' + parts[0], '0'); // banco.
        } else if (cited.has(parts[0]) || current[parts[0]]) addColumns(parts[0], cited.get(parts[0]) || current[parts[0]], '0'); // tabela. ou apelido.
        else {
          // SQL Server: "vendas." lista as tabelas do schema vendas.
          const prefix = parts[0] + '.';
          for (const table of Object.keys(current)) if (table.startsWith(prefix)) add(table.slice(prefix.length), Kind.Struct, 'tabela · ' + parts[0], '0');
        }
        return { suggestions };
      }

      // O espaço só abre a lista onde se espera um nome de tabela; no resto, só digitando ou com Ctrl+Espaço.
      const wantsTable = /\b(from|join|update|into|table|describe|desc|truncate)\s+$/i.test(before) || /\b(from|join)\s+[^;]*,\s*$/i.test(before);
      const wantsDatabase = /\buse\s+$/i.test(before) || /\bsearch_path\s+(to|=)\s*$/i.test(before);
      if (context.triggerCharacter === ' ' && !wantsTable && !wantsDatabase) return { suggestions: [] };

      if (wantsDatabase) {
        for (const name of schema.names) add(name, Kind.Module, pane.space, '0');
        return { suggestions };
      }
      for (const table of Object.keys(current)) add(table, Kind.Struct, 'tabela · ' + schema.current, wantsTable ? '0' : '2');
      if (pane.engine !== 'Sqlite') for (const name of schema.names) add(name, Kind.Module, pane.space, wantsTable ? '1' : '3');
      if (!wantsTable) {
        const seen = new Set();
        for (const [name, columns] of cited) {
          if (seen.has(columns)) continue;
          seen.add(columns);
          addColumns(name, columns, '0');
        }
        for (const [alias, columns] of cited) if (!current[alias] && columns) add(alias, Kind.Variable, 'apelido', '1');
        for (const keyword of DB_KEYWORDS) add(keyword, Kind.Keyword, '', '4', keyword);
      }
      return { suggestions };
    },
  };
  for (const language of ['mysql', 'pgsql', 'sql']) monaco.languages.registerCompletionItemProvider(language, provider);
}

function openDb(info) {
  if (panes.has(info.id)) return;
  const pane = new DbPane(info);
  panes.set(pane.id, pane);
  const tab = new Tab(pane);
  tabs.push(tab);
  activateTab(tab, pane);
  updateEmptyState();
}

function handleDbMessage(msg) {
  if (msg.type === 'openDb') {
    openDb(msg);
    return true;
  }
  if (typeof msg.type !== 'string' || !/^db[A-Z]/.test(msg.type)) return false;
  const pane = panes.get(msg.id);
  if (!pane || pane.kind !== 'db') return true;
  switch (msg.type) {
    case 'dbState':
      pane.onState(msg);
      break;
    case 'dbBusy':
      pane.onBusy(msg);
      break;
    case 'dbResult':
      pane.onResult(msg);
      break;
    case 'dbConfirm':
      pane.onConfirm(msg);
      break;
    case 'dbSchema':
      pane.schema = { current: msg.current || null, names: msg.names || [], system: msg.system || [], databases: msg.databases || {} };
      pane.renderSpaces();
      break;
    case 'dbSpaces':
      pane.schema.names = msg.names || [];
      pane.schema.system = msg.system || [];
      pane.renderSpaces();
      break;
    case 'dbEdited':
      pane.onEdited(msg);
      break;
    case 'dbInsert':
      pane.insert(msg.text, !!msg.run);
      break;
  }
  return true;
}
