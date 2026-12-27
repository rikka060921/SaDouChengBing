(() => {
    const root = document.getElementById('intake');
    if (!root) return;
    const all = (selector, parent = root) => Array.from(parent.querySelectorAll(selector));
    const picks = all('[data-pick]');
    const count = root.querySelector('[data-count]');
    const editing = !!root.querySelector('#intake-editor');
    const refresh = () => {
        if (!count) return;
        const n = picks.filter(x => x.checked).length;
        count.textContent = editing ? '已勾选 ' + n + ' 项' : '已选 ' + n + ' 条已有记录 · 每批最多 60 项';
        count.classList.toggle('text-danger', n > 60);
    };
    root.addEventListener('change', e => {
        if (e.target.matches('[data-field]')) {
            const row = e.target.closest('[data-edit-row]');
            if (row) row.querySelector('[data-pick]').checked = true;
        }
        refresh();
    });
    all('[data-select]').forEach(b => b.addEventListener('click', () => {
        for (const p of picks) {
            if (b.dataset.select === 'none') p.checked = false;
            else if (p.closest('[data-safe="yes"]')) p.checked = true;
        }
        refresh();
    }));
    const search = root.querySelector('#intake-search');
    search?.addEventListener('input', () => {
        const term = search.value.trim().toLowerCase();
        for (const group of all('.intake-source')) {
            let found = 0;
            for (const row of all('[data-source]', group)) {
                row.hidden = !row.textContent.toLowerCase().includes(term);
                if (!row.hidden) found++;
            }
            group.hidden = !found;
            if (term && found) group.open = true;
        }
    });
    all('[data-pick-source]').forEach(b => b.addEventListener('click', () => {
        const type = b.dataset.pickSource;
        for (const row of all('[data-source]:not([hidden])', b.closest('details'))) {
            row.querySelector('input').checked = type === 'all' || row.dataset[type] === 'missing';
        }
        refresh();
    }));
    root.querySelector('[data-apply]')?.addEventListener('click', () => {
        let changed = 0;
        for (const row of all('[data-edit-row]')) {
            if (!row.querySelector('[data-pick]').checked) continue;
            let touched = false;
            for (const field of all('[data-bulk] [data-field]')) {
                if (!field.value) continue;
                const target = row.querySelector('[data-field="' + field.dataset.field + '"]');
                if (!target || target.disabled) continue;
                if (root.querySelector('[data-gaps-only]').checked && ['owner', 'due'].includes(field.dataset.field)
                    && (target.value || target.dataset.originalOwner)) continue;
                const value = field.value === '-1' && !target.querySelector('option[value="-1"]') ? '' : field.value;
                if (value !== target.value) { target.value = value; touched = true; }
            }
            if (touched) changed++;
        }
        root.querySelector('#bulk-status').textContent = changed
            ? '已调整 ' + changed + ' 行草案，尚未写入。' : '没有变化，请先勾选任务、设置要修改的字段。';
    });
    const enable = () => all('button[data-busy]').forEach(b => {
        b.disabled = false;
        b.textContent = b.dataset.busy;
        delete b.dataset.busy;
    });
    root.addEventListener('submit', e => {
        if (!e.submitter || e.submitter.hasAttribute('formaction')) return;
        e.submitter.dataset.busy = e.submitter.textContent;
        e.submitter.disabled = true;
        e.submitter.textContent = '处理中…';
    });
    window.addEventListener('pageshow', () => { enable(); refresh(); });
    refresh();
})();
