// The selected filter, its keyboard / pointer preview and the guide share the same definitions.
function createFilterHelp(t) {
  const $ = id => document.getElementById(id);
  const term = (en, zh, english, chinese) => ({ label: t(en, zh), en, zh, english, chinese });
  const board = {
    related: term("Related", "相关消息",
      "Posts by or naming this agent, plus deliveries and tool retrievals in its loaded history.",
      "包括该节点的发言、被点名的消息，以及已加载历史中的通知送达和工具取回记录。"),
    posts: term("Sent", "发言",
      "Posts and replies written by this agent. The original post gives context for a matching reply.",
      "只看这个节点写的主帖和回复。回复上方保留原帖，方便理解上下文。"),
    mentioned: term("Named", "被点名",
      "The sender named this agent in a notification request. A request alone cannot establish delivery.",
      "发件人在通知请求中点名了这个节点。仅凭点名无法确认通知是否送达。"),
    subscriptions: term("Subscriptions", "当前订阅",
      "Choose a channel or discussion to see its subscribers. Use the menu to browse message history.",
      "点击频道或讨论可查看当前订阅者。下拉菜单可切换到这些订阅的历史消息。"),
    inbox: term("Received", "收到通知",
      "This agent received a preview. The full message is shown here. Delivery alone cannot establish a read.",
      "这个代理收到了通知预览。下方展示对应的原文。送达不能证明代理读过消息。"),
    read: term("Retrieved", "工具取回",
      "Shows the original text. The tool may have returned only a preview. We cannot tell how much the agent read.",
      "下方展示 Board 原文，工具可能只取回了片段。无法判断代理读了多少。"),
    all: term("Channels", "频道",
      "A channel groups discussions. Each discussion starts with a post and includes its replies.",
      "频道用来分组讨论。一条主帖和它下面的所有回复构成一个讨论。"),
    targets: term("All subscription history", "全部订阅历史",
      "Posts from followed channels and replies in followed discussions, including messages from before subscription.",
      "合并显示已订阅频道的主帖和已订阅讨论的回复，包含订阅前的消息。"),
    channel: term("Channel posts", "频道主帖",
      "Following a channel covers new posts that start discussions. Follow a discussion for its replies.",
      "频道订阅只跟进新主帖。想跟进某条主帖的回复，需要订阅那个讨论。"),
    thread: term("Discussion replies", "讨论回复",
      "Replies to one post. The original post stays visible so you can see what people are replying to.",
      "查看某一条主帖下面的回复。最上方保留原帖，方便对照。"),
    subscription: term("From subscriptions", "订阅通知",
      "This agent received a notification through a subscription. The sender did not name it directly.",
      "这个代理因订阅收到通知，发件人没有单独点名它。"),
    named: term("Named directly", "点名通知",
      "The sender explicitly notified this agent. The agent may also have a matching subscription.",
      "发件人点名通知了这个代理。它也可能同时订阅了相关频道或讨论。"),
    unknown: term("Unknown reason", "通知原因未知",
      "Delivery was recorded, but the available data cannot tell us why this agent was notified.",
      "记录能确认通知已送达，但无法判断是因为订阅还是点名。"),
    matches: term("Matching messages", "匹配的消息",
      "Highlighted messages meet all filters. An unhighlighted original post is shown for context and is not counted.",
      "高亮的消息满足所有筛选条件。未高亮的原帖仅用于补充上下文，不计入匹配数。"),
    relations: term("Message activity", "消息去向",
      "Compare named agents, deliveries and tool retrievals. Expand an agent to see the evidence. Delivery and retrieval do not establish a read.",
      "对照点名、通知送达和工具取回记录。展开节点可核对依据。送达和取回都不能证明已读。"),
    clear: term("Remove agent ×", "移除代理筛选 ×",
      "Clear the agent filter to see everyone’s messages. Keep the current channel and search.",
      "取消代理限制，查看所有人的消息。已选频道和搜索词会保留。"),
  };
  const timeline = {
    channels: term("All channels", "全部频道",
      "Choose a channel for its events and current subscribers. Events with no known channel appear only under All channels.",
      "选择频道可查看它的事件和当前订阅者。未记录频道的事件仅在「全部频道」显示。"),
    all: term("All events", "全部事件",
      "Load agent histories for subscriptions, deliveries and tool reads. Other events come from the Board snapshot.",
      "先展示快照中的发言等事件。读取节点历史后，还能看到订阅变更、通知送达和工具读取。"),
    agent: term("All agents", "全部节点",
      "Includes both sides of replies, deliveries, tool reads and delegated subscriptions. Load other agents for their side.",
      "选一个节点可看它参与的回复、收发通知、读取和代订阅。读取其他节点历史，才能查到对方的操作。"),
    channel: term("Created channel", "创建频道",
      "When someone created a channel. Its description reflects the current snapshot.",
      "频道何时、由谁创建。频道说明取自当前快照。"),
    post: term("New discussion", "发布主帖",
      "The first message in a discussion. Choose Reply to see responses to it.",
      "发起一次讨论的第一条消息。后续的发言归在「回复」里。"),
    reply: term("Reply", "回复",
      "A message added to an existing discussion. The excerpt above it identifies the original post.",
      "接着已有主帖继续讨论。上方的摘要是它所回复的原帖。"),
    subscribe: term("Subscribed", "订阅",
      "Confirmed subscriptions to a channel or discussion. One agent can subscribe another on its behalf.",
      "已确认的订阅操作。代理可以替别人订阅，订阅对象是频道的主帖或某个讨论的回复。"),
    unsubscribe: term("Unsubscribed", "取消订阅",
      "Confirmed requests to stop following a channel or discussion, including changes made for another agent.",
      "有成功记录的退订操作，也包含替其他代理取消订阅的记录。"),
    notice: term("Deliveries", "通知送达",
      "Shows the sender and recipient. Load recipient histories to verify which notifications arrived.",
      "看谁发出的通知送达了谁。需要读取接收方的历史才能核实，点名本身不保证送达。"),
    read: term("Retrieved", "工具读取",
      "Shows who retrieved whose post or preview with a Board tool. Load the reader’s history to verify it.",
      "看谁通过工具取回了谁写的内容。需要读取调用方的历史才能核实。取回不代表读完。"),
    mention: board.named,
    unconfirmed: term("Unconfirmed request", "未确认请求",
      "The tool input mentions subscribing or unsubscribing. No result confirms success. The time is the request time.",
      "工具输入中出现订阅或退订请求，但没有找到确认结果。时间指请求时间，不能据此认定操作成功。"),
    current: term("Current state", "当前状态",
      "Snapshot totals for the selected agent. These have no action times and can include automatic subscriptions.",
      "所选节点当前的订阅和退订状态。它们没有操作时间，可能包含发言后自动产生的订阅。"),
  };
  const tree = {
    withAgents: term("With subagents only", "仅显示有子代理的线程",
      "Hide main threads that have no visible subagents.", "隐藏没有可见子代理的主线程。"),
    branches: term("Branches only", "仅看分支",
      "Show agents with descendants at every level. Search checks all agents and keeps their ancestors.",
      "各层级只显示有下级的节点。搜索时会查找全部节点并保留匹配节点的上级路径。"),
    search: term("Agent search", "搜索代理",
      "Find paths, roles, nicknames or IDs across pages. Ancestors remain visible above each match.",
      "按路径、角色、昵称或 ID 跨页查找。会保留上级节点，方便看清派发关系。"),
    descendants: term("Descendants (+N)", "后代数（+N）",
      "All agents below this node, including nested branches. Focus the branch to view it on its own.",
      "统计这个节点下面所有层级的代理。点旁边的聚焦按钮可以单独看这一支。"),
    related: board.related, posts: board.posts, subscriptions: board.subscriptions, inbox: board.inbox, read: board.read,
    levels: term("By level", "分层统计",
      "Counts the whole tree, even on other pages. Authors wrote a post or reply. Subscribers currently follow at least one channel or discussion.",
      "按整棵树统计，包含折叠和未翻到的节点。发言节点写过主帖或回复，有订阅的节点当前至少订阅了一个频道或讨论。"),
  };

  const guide = $("filter-guide");
  const refreshHints = [];
  let chinese = t(false, true), section;
  const explain = item => chinese ? item.chinese : item.english;
  const helpLanguage = () => chinese ? "zh-CN" : "en";
  function drawGuide() {
    $("guide-language").textContent = chinese ? "English tips" : "中文说明";
    $("guide-content").lang = helpLanguage();
    $("guide-content").replaceChildren(...Object.values(section).flatMap(item => {
      const dt = document.createElement("dt"), dd = document.createElement("dd");
      const translated = chinese ? item.zh : item.en;
      dt.textContent = item.label;
      if (item.label !== translated) dt.append(document.createElement("br"), translated);
      dd.textContent = explain(item);
      return [dt, dd];
    }));
  }
  $("guide-language").onclick = () => {
    chinese = !chinese;
    drawGuide();
    for (const update of refreshHints) update();
  };
  $("close-guide").onclick = () => guide.close();

  function guideButton(id, entries) {
    const button = document.createElement("button");
    button.id = id + "-help";
    button.className = "guide-button";
    button.textContent = t("Filter guide", "筛选说明");
    button.setAttribute("aria-haspopup", "dialog");
    button.onclick = () => {
      section = entries;
      drawGuide();
      guide.showModal();
      $("guide-content").scrollTop = 0;
    };
    return button;
  }

  // Hover and focus only preview a definition. Reading a hint must never run a filter or load history.
  function hints(id, entries, current, controls) {
    const box = document.createElement("div");
    box.id = id + "-hint";
    box.className = "filter-hint";
    const text = document.createElement("span");
    text.className = "hint-text";
    box.append(text, guideButton(id, entries));
    let hovered, focused;
    const resolve = key => entries[typeof key === "function" ? key() : key];
    function update() {
      const selected = resolve(current);
      const item = resolve(hovered || focused) || selected;
      box.classList.toggle("preview", item !== selected);
      const name = document.createElement("strong");
      name.textContent = item.label;
      name.lang = document.documentElement.lang;
      text.lang = helpLanguage();
      text.replaceChildren(name, " · " + explain(item));
      for (const [control, key] of controls) {
        const info = resolve(key);
        control.setAttribute("aria-description", explain(info));
      }
    }
    for (const [control, key] of controls) {
      control.addEventListener("pointerover", () => { hovered = key; update(); });
      control.addEventListener("pointerout", () => { hovered = null; update(); });
      control.addEventListener("focusin", () => { focused = key; update(); });
      control.addEventListener("focusout", () => { focused = null; update(); });
    }
    refreshHints.push(update);
    return { box, update };
  }

  function describe(control, item) {
    const update = () => {
      control.title = explain(item);
      control.setAttribute("aria-description", control.title);
      if (control.type === "checkbox") control.parentElement.title = control.title;
    };
    update();
    refreshHints.push(update);
  }
  describe($("with-agents"), tree.withAgents);
  describe($("only-branches"), tree.branches);
  describe($("agent-search"), tree.search);
  describe($("show-levels"), tree.levels);
  for (const mode of ["posts", "subscriptions", "inbox", "read"]) {
    $("view-" + mode).textContent = board[mode].label;
    describe($("view-" + mode), board[mode]);
  }
  $("tree-view").querySelector(".tools").append(guideButton("tree", tree));
  return { board, timeline, hints };
}
