function createMessageDetails(t, element, timestamp, openAgent, openTimeline, close) {
  // Named paths describe the request. Only loaded, matching histories establish events.
  function evidence(data, post) {
    const rows = new Map();
    const paths = new Set(post.notifiedPaths);
    let loaded = 0, partial = 0, unresolved = 0;
    for (const path of paths) {
      const node = data.nodeAt(path, post.createdAt);
      if (!node) unresolved++;
      rows.set(node?.id ?? path, { node, path, named: true, reads: [] });
    }
    const matches = item => item.id === post.id && item.threadId === post.threadId;
    for (const [id, record] of data.activity) {
      const node = data.nodes.get(id);
      if (!node || record.unavailable) continue;
      loaded++;
      if (record.partial) partial++;
      const notice = post.nodeId !== id && record.items.find(matches);
      const reads = (record.reads || []).filter(matches).sort((a, b) => a.at - b.at);
      if (!rows.has(id) && !notice && !reads.length) continue;
      // A reused or ambiguous named path cannot be assigned to this particular agent.
      const unknown = !post.silent && (!post.notifiedPaths || !node.path || paths.has(node.path));
      const named = rows.has(id) ? true : unknown ? null : false;
      rows.set(id, { node, path: node.path, named, reads, notice, record });
    }
    return { rows, loaded, partial, unresolved };
  }

  function agentButton(node, className, label = node.titleForBoard) {
    const button = element("button", className);
    button.append(boardPath(label));
    button.title = t("Show related messages", "查看相关消息") + " · " + node.titleForBoard;
    button.addEventListener("click", () => openAgent(node.id, "related"));
    return button;
  }

  function author(data, post) {
    const node = data.nodes.get(post.nodeId);
    return node ? agentButton(node, "relation-author") : element("span", "relation-author", post.author);
  }

  function proof(row, post, time) {
    const { node, named, reads, notice, record } = row;
    const detail = element("tr", "proof-row");
    const cell = detail.insertCell();
    cell.colSpan = 4;
    const events = [];
    if (named) events.push([post.createdAt, t("Named by ", "发帖时由 ") + post.author + t("", " 点名")]);
    if (notice) events.push([notice.receivedAt, t("Board notification in this agent’s history", "该 Agent 的历史中有 Board 通知")]);
    if (reads.length) {
      const parts = reads.filter(read => read.partial).length;
      const full = reads.length - parts;
      const counts = [];
      if (full) counts.push(t("Full message × " + full, "完整消息 " + full + " 次"));
      if (parts) counts.push(t("Preview or excerpt × " + parts, "预览或片段 " + parts + " 次"));
      cell.append(element("div", "proof-counts", counts.join(" · ")));
      for (const read of reads) {
        const tool = read.source === "thread" ? "read_thread" : "read_post";
        events.push([read.at, tool + (read.partial ? t(" returned a preview or excerpt", " 返回了预览或片段")
          : t(" returned the full message", " 返回了完整消息"))]);
      }
    }
    for (const [at, text] of events.sort((a, b) => a[0] - b[0])) {
      const line = element("div", "proof-event");
      line.append(time(at), element("span", "", text));
      cell.append(line);
    }
    detail.dataset.agent = node.id;
    if (!record || record.partial) cell.append(element("div", "proof-warning", !record
      ? t("History not loaded for this agent.", "尚未读取该 Agent 的历史。")
      : t("This agent’s history is incomplete.", "该 Agent 的历史不完整。")));
    cell.append(agentButton(node, "proof-agent", t("View related messages", "查看该 Agent 的相关消息")));
    return detail;
  }

  function tableFor(rows, post, proofId, time) {
    const table = element("table", "relation-data");
    table.setAttribute("aria-label", t("Message activity by agent", "各 Agent 的消息去向记录"));
    const columns = ["Agent", t("Named", "点名"), t("Delivered", "通知送达"), t("Last retrieval", "最近取回")];
    const header = table.createTHead().insertRow();
    for (const label of columns) {
      const th = element("th", "", label);
      th.scope = "col";
      header.append(th);
    }
    const body = table.createTBody();
    let active, detail;
    for (const row of rows.values()) {
      const { node, path, named, notice, reads } = row;
      const tr = body.insertRow();
      tr.className = "relation-row";
      if (path) tr.dataset.path = path;
      const who = tr.insertCell();
      function cell(className, value, label) {
        const td = tr.insertCell();
        td.className = className;
        td.dataset.col = label;
        td.append(value || "—");
        if (!value) td.classList.add("no-record");
        return td;
      }
      const mention = cell("relation-named", named === null ? t("Unknown", "未知")
        : named ? t("Yes", "是") : t("No", "否"), columns[1]);
      if (named) mention.classList.add("named");
      cell("relation-delivered", notice && time(notice.receivedAt), t("Delivered", "送达"));
      const latest = reads.at(-1);
      const read = cell("relation-read", latest && time(latest.at), t("Retrieved", "取回"));
      if (latest) read.append(latest.partial ? t(" excerpt", " 片段") : t(" full", " 全文"));

      if (!node) {
        who.append(element("span", "unmatched-path", path));
        continue;
      }
      const toggle = element("button", "proof-toggle");
      tr.dataset.agent = toggle.dataset.agent = node.id;
      const name = element("span", "");
      name.append(boardPath(node.titleForBoard));
      toggle.append(icon("right"), name);
      toggle.setAttribute("aria-label", t("Show or hide records for ", "展开或收起记录 · ") + node.titleForBoard);
      toggle.setAttribute("aria-expanded", "false");
      who.append(toggle);
      function expand() {
        const collapse = active === toggle;
        if (active) {
          active.setAttribute("aria-expanded", "false");
          detail.remove();
          active = null;
        }
        if (collapse) return;
        active = toggle;
        active.setAttribute("aria-expanded", "true");
        detail = proof(row, post, time);
        tr.after(detail);
      }
      toggle.addEventListener("click", expand);
      if (proofId === node.id) expand();
    }
    return table;
  }

  return (data, post, original, proofId) => {
    const { rows, loaded, partial, unresolved } = evidence(data, post);
    const total = data.nodes.size;
    const day = new Date(post.createdAt).toDateString();
    function time(ms) {
      const date = new Date(ms);
      const label = timestamp(ms);
      const item = element("time", "", date.toDateString() === day ? date.toTimeString().slice(0, 8) : label);
      item.dateTime = date.toISOString();
      item.title = label;
      return item;
    }
    const pane = element("aside", "");
    pane.id = "relations";
    pane.dataset.coverage = !loaded ? "none" : partial || loaded < total ? "partial" : "complete";
    pane.setAttribute("aria-labelledby", "relation-title");
    const heading = element("div", "relation-heading");
    const title = element("h3", "", t("Message activity", "消息去向"));
    title.id = "relation-title";
    const dismiss = element("button", "");
    dismiss.id = "close-relations";
    dismiss.title = t("Close message activity", "关闭消息去向");
    dismiss.setAttribute("aria-label", dismiss.title);
    dismiss.append(icon("close"));
    dismiss.addEventListener("click", close);
    heading.append(title, dismiss);
    const sent = element("div", "");
    sent.id = "relation-sent";
    const reply = post !== original;
    sent.append(author(data, post), reply ? t("Reply", "回复") : t("Post", "主帖"), time(post.createdAt));
    pane.append(heading, sent);
    if (reply) {
      const context = element("div", "", t("Reply to ", "回复主帖 · "));
      context.id = "relation-reply";
      context.append(author(data, original), " · ", original.text.length > 100 ? original.text.slice(0, 100) + "…" : original.text);
      pane.append(context);
    }
    const summary = element("div", "relation-summary");
    const count = rows.size - unresolved;
    const coverage = element("span", "", t(`Checked ${loaded}/${total} histories`, `已核对 ${loaded}/${total} 份历史`));
    coverage.id = "relation-coverage";
    if (partial) coverage.append(t(` · ${partial} incomplete`, ` · ${partial} 份不完整`));
    if (count) summary.append(element("span", "", t(count === 1 ? "1 agent" : count + " agents", `涉及 ${count} 个 Agent`)));
    summary.append(coverage);
    pane.append(summary);
    if (unresolved) pane.append(element("p", "relation-warning",
      t(`Unmatched named paths · ${unresolved}`, `另有 ${unresolved} 个点名路径无法匹配到唯一节点。`)));
    if (post.silent || !post.notifiedPaths) pane.append(element("p", "relation-warning", post.silent
      ? t("Silent post · no notifications requested", "静默发布 · 不发送通知")
      : t("Named recipients unavailable.", "点名记录不可用。")));
    else if (!post.notifiedPaths.length) pane.append(element("p", "relation-empty", t("No one named.", "未点名。")));
    if (rows.size) pane.append(tableFor(rows, post, proofId, time));
    else pane.append(element("p", "relation-empty", loaded
      ? t("No matching records in the loaded histories.", "已读取的历史中未找到匹配记录。")
      : t("No agent histories loaded.", "尚未读取节点历史。")));
    const note = element("p", "relation-note", t(
      "— means no record was found. A mention does not prove delivery. Delivery and retrieval do not prove that the message was read.",
      "— 表示未查到记录。点名不能证明送达，通知送达和工具取回都不能证明已读。"));
    const timeline = element("button", "", loaded < total
      ? t("Open timeline to load more histories", "去时间线读取更多节点历史") : t("View timeline", "查看时间线"));
    timeline.id = "relation-timeline";
    timeline.addEventListener("click", () => openTimeline());
    pane.append(note, timeline);
    return pane;
  };
}
