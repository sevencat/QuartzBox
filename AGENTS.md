<!-- bds-agent-instructions-v1 -->

# Agent Instructions

本项目用 `bds`（BeadSharp，bd 兼容的轻量任务追踪器）管理任务、依赖与进度。任务状态只存在本地
`.bdsharp/`（`bdsharp.db` 加 `issues.jsonl` 导出）：不要手工编辑这些文件，也不要读写 bd 的 `.beads`
目录。计划、进度、待办与经验都记在 `bds` 里，不要另外创建 `TODO.md` / `MEMORY.md` 之类的临时文件。

`issues.jsonl` 只是导出副本，真正的数据在 `bdsharp.db`；需要给人看或随仓库提交时运行
`bds sync --flush-only`，不要手工改 JSONL，也不要反过来导入。

## 快速参考

```bash
bds ready                              # 查看无阻塞的可执行任务
bds show <id>                          # 查看任务详情
bds update <id> --status in_progress    # 认领任务
bds close <id> --reason "完成说明"       # 关闭任务
bds prime                              # 刷新完整工作流上下文
bds sync --flush-only                  # 提交前刷新 .bdsharp/issues.jsonl
```

## 非交互式命令

调用文件或远程命令时始终带非交互参数，避免卡在确认提示上：

- 文件操作：`cp -f`、`mv -f`、`rm -f`、`rm -rf`
- 远程/包管理：`scp -o BatchMode=yes`、`ssh -o BatchMode=yes`、`apt-get -y`
- PowerShell：`Remove-Item -Confirm:$false -Force`、`Copy-Item -Force`

## 工作流规则（Cline / CodeBuddy）

### 1. 快捷执行指令（“继续” / “go”）

用户只回复“继续”“go”“continue”“next”时，不必二次确认，直接执行：

1. **检查断点**：`bds list --status=in_progress`，有进行中的任务就 `bds show <id>` 从断点继续；
2. **领取新任务**：否则 `bds ready` 取最高优先级就绪任务；列表为空则汇报被阻塞的任务及原因后停止；
3. **认领并评估**：`bds update <id> --status in_progress` 后 `bds show <id>` 读完整需求，体量过大先拆分；
4. **验证并关闭**：编译/测试通过后立即 `bds close <id> --reason "完成内容与测试结果"`；
5. **暂存并汇报**：`git add` 本次改动，汇报任务 ID 与改动摘要，然后停下等待用户确认。

### 2. 任务体量评估与自动拆分

`feature` / `task` 若无法在一次干净的会话内完成并验证测试，或实现中发现未预料的前置重构，
就不要在单个任务里硬做完，就地拆分：

- **开工前**：`bds update <当前ID> --type epic`，再 `bds create "子任务标题" --parent <当前ID> --type task`，
  用 `bds dep add <子任务2> <子任务1>` 建立先后依赖，然后重新 `bds ready` 领取第一个无阻塞子任务。
- **开发中**：先做完当前任务已写的部分，剩余需求新建任务，并用
  `bds dep add <新ID> <当前ID> --type discovered-from` 记录来源，验证后照常关闭当前任务。

## Git 约定（只暂存，不提交）

- **允许**：`git status`、`git diff`、`git add <文件>`，把完成或阶段性的改动放进暂存区供用户查看。
- **禁止**：除非用户在当前这一轮明确要求，否则**绝不**执行 `git commit`、`git push`，也不改写历史。
- **先确认**：`git reset --hard`、`git checkout -- .`、`git clean`、`bds delete` 等破坏性操作，
  先说明影响再等用户同意。

## 每个任务的收尾清单

1. **补齐任务单**：发现的遗留问题或新需求用 `bds create` 建单，并用 `discovered-from` 关联当前任务。
2. **跑质量门禁**：代码有改动就跑构建、测试与静态检查，全部通过才关闭。
3. **必须关闭**：`bds close <id> --reason "完成了什么、通过了什么测试"`，不要留在 `in_progress`。
4. **暂存改动**：`git add` 本次涉及的文件。
5. **汇报并停下**：任务 ID、暂存文件、验证结果、下一个 `bds ready` 预览，然后等待用户。

需要完整命令参考时运行 `bds prime` 或 `bds onboard --full`。

<!-- end-bds-agent-instructions -->
