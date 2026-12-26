using System.Globalization;
using System.Text;
using ClassroomKit.Core.ContextMenu;
using static ClassroomKit.Tests.Harness;

namespace ClassroomKit.Tests;

/// <summary>纯内存假注册表/写入器 + 临时目录账本；绝不对真实注册表或系统目录执行写入。</summary>
internal static class ContextMenuTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
    private const string Hex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static async Task RunAsync()
    {
        await Run("右键菜单：扫描 ID 过滤与隐藏/恢复安全生命周期", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            var scan = c.Svc.Scan();
            Eq(1, scan.Groups.Count, "单个经典动词分组");
            Eq(1, scan.PhysicalSourceCount, "物理来源数");
            var st = scan.Groups[0].Sources.Single();
            Eq(ContextMenuSourceState.Hideable, st.State, "普通未标记 HKCU 项可隐藏");
            True(st.CanHide && !st.CanRestore, "仅显示隐藏操作");
            Contains(st.Source.DetailText, "demo.exe", "只展示命令文本且不执行");
            Eq("\"" + @"C:\Program Files\Demo\demo.exe" + "\" --open", st.Source.CommandText, "命令文本原样展示");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "隐藏成功");
            Eq("1", c.World.Find(t)!.Marker, "只写精确字符串 1");
            var rec = Load(c).Document.Records.Single();
            Eq(ContextMenuLedgerStates.Hidden, rec.State, "账本提交 hidden");
            Eq(t.IdentityKey, rec.Target.IdentityKey, "账本目标 ID");
            True(rec.Fingerprint is { Length: 64 } && rec.ConfirmedFingerprint is null, "保存基线指纹");
            var managed = c.Svc.Scan().Groups.Single().Sources.Single();
            Eq(ContextMenuSourceState.ManagedHidden, managed.State, "账本归属下显示已托管隐藏");
            True(managed.CanRestore && !managed.CanHide, "仅显示恢复操作");
            c.Advance();
            True(c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "恢复成功");
            Eq<string?>(null, c.World.Find(t)!.Marker, "仅删除本工具标记");
            Eq(0, Load(c).Document.Records.Count, "恢复后移除本工具账本记录");
        });

        await Run("右键菜单：写入器返回 false/抛异常时回滚 pending，不误报成功", () =>
        {
            foreach (var mode in new[] { "false", "throw" })
            {
                var c = new Ctx();
                var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
                if (mode == "false") c.Writer.ReturnSet = false; else c.Writer.ThrowSet = true;
                var r = c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha");
                False(r.Ok, mode + " 不得汇报成功");
                Eq<string?>(null, c.World.Find(t)!.Marker, "未写入标记");
                var loaded = Load(c); True(loaded.Error is null, "回滚后的账本可解析");
                Eq(0, loaded.Document.Records.Count, "回滚 pending 记录");
            }
        });

        await Run("右键菜单：恢复仅 writer==true 且无异常才归因本工具删除", () =>
        {
            foreach (var mode in new[] { "false", "throw", "external" })
            {
                var c = new Ctx();
                var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
                True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "先建立本工具隐藏");
                if (mode == "external")
                {
                    // 值在恢复调用前已由外部删除：初始回读即不一致，服务不应调用写入器、不能清理归属或冒认恢复。
                    c.World.Mark(t, null);
                    c.Writer.ReportDeleteSuccessWhenMissing = true;
                    c.Advance();
                    var early = c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha");
                    False(early.Ok, "账本与外部删除后的注册表不一致不得恢复成功");
                    Contains(early.Message, "账本与注册表不一致", "报告初始漂移");
                    Eq(0, c.Writer.DeleteCalls, "初始不一致时不调用写入器");
                    Eq(1, Load(c).Document.Records.Count, "不冒认删除也不丢弃归属记录");
                    continue;
                }
                if (mode == "false") { c.Writer.ReturnDelete = false; c.Writer.RemoveEvenOnDeleteFailure = true; }
                if (mode == "throw") { c.Writer.ThrowDelete = true; c.Writer.RemoveEvenOnDeleteFailure = true; }
                c.Advance();
                var r = c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha");
                {
                    False(r.Ok, mode + " 不得称成功恢复");
                    Contains(r.Message, "无法确认本次由本工具删除", "中性归因");
                    False(r.Message.Contains("已删除本工具写入", StringComparison.Ordinal), "不冒认删除");
                    Contains(r.Message, mode == "throw" ? "删除调用抛出异常" : "写入器返回 false", "说明真实原因");
                }
                Eq(0, Load(c).Document.Records.Count, "仅清理本工具账本记录");
                Eq<string?>(null, c.World.Find(t)!.Marker, "未重建或改写外部已删除的值");
            }
        });

        await Run("右键菜单：孤立账本只读诊断，二次确认后仅归档不改注册表", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Orphan", "孤立条目");
            True(c.Svc.Scan().Orphans.Count == 0, "初始无孤立记录");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Orphan").Ok, "隐藏成功");
            // 健康 hidden 且仍精确为 1：禁止归档，必须走恢复。
            var healthy = c.Svc.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Orphan", confirm: true);
            False(healthy.Ok, "健康隐藏记录不能直接归档");
            Eq(1, Load(c).Document.Records.Count, "健康记录仍在账本");
            // 键/值完全消失：不重建，只读发现孤立。
            c.World.Remove(t);
            var scan = c.Svc.Scan();
            Eq(1, scan.Orphans.Count, "扫出孤立账本记录");
            var orphan = scan.Orphans.Single();
            Eq(t.IdentityKey, orphan.Record.Target.IdentityKey, "孤立目标");
            Contains(orphan.DisplayName + orphan.DetailText + orphan.ActionHint, "账本", "提供只读账本说明");
            False(orphan.ArchiveButtonText.Length == 0, "提供归档确认入口文案");
            var unconfirmed = c.Svc.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Orphan");
            True(unconfirmed.NeedsConfirmation && !unconfirmed.Ok, "归档必须二次确认");
            Eq(1, Load(c).Document.Records.Count, "未确认账本不变");
            var archived = c.Svc.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Orphan", confirm: true);
            True(archived.Ok, "确认后仅归档");
            Eq(0, Load(c).Document.Records.Count, "账本记录移除");
            True(c.World.Find(t) is null, "绝不重建注册表键");
        });

        await Run("右键菜单：漂移值不盲删，明确确认恢复后仅归档", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "隐藏成功");
            c.World.Mark(t, "2");
            var scan = c.Svc.Scan();
            var st = scan.Groups.Single().Sources.Single();
            Eq(ContextMenuSourceState.Drifted, st.State, "值变为非本工具精确 1 属漂移");
            False(c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha", confirmDrift: true).Ok, "不得删除别家值 2");
            Eq("2", c.World.Find(t)!.Marker, "漂移值保留");
            c.World.Mark(t, null);
            var archived = c.Svc.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Alpha", confirm: true);
            True(archived.Ok, "hidden 但值已不存在可仅归档");
            Eq(0, Load(c).Document.Records.Count, "账本记录移除");
            True(c.World.Find(t) is not null, "未删除键");
        });

        await Run("右键菜单：十个 HKCU 场景与 32/64 位视图均可隐藏、回读并恢复", () =>
        {
            var c = new Ctx();
            var targets = new List<ContextMenuTarget>();
            Eq(10, ContextMenuScopes.All.Count, "冻结十个白名单场景");
            foreach (var scope in ContextMenuScopes.All)
                foreach (var view in new[] { ContextMenuRegistryView.Registry64, ContextMenuRegistryView.Registry32 })
                    targets.Add(c.World.Add(scope.Id, view, "ScopeVerb", "场景 " + scope.Id + " " + view, hive: ContextMenuHive.HKCU));
            Eq(20, targets.Count, "十个场景 × 两个视图的 HKCU 普通直接动词");
            var initial = c.Svc.Scan();
            Eq(20, initial.HideableSourceCount, "全部 20 个来源可隐藏");
            Eq(10, initial.Groups.Count, "同场景同键的 32/64 视图聚合展示");
            foreach (var t in targets)
            {
                var st = Source(initial, t);
                Eq(ContextMenuSourceState.Hideable, st.State, t.ScopeId + " " + t.View + " 可隐藏");
                True(st.CanHide && !st.CanRestore, "显示隐藏按钮");
            }
            foreach (var t in targets)
            {
                var hiddenResult = c.Svc.HideCurrentUser(t.ScopeId, t.View, "ScopeVerb");
                True(hiddenResult.Ok, t.ScopeId + " " + t.View + " 隐藏：" + hiddenResult.Message);
                Eq("1", c.World.Find(t)!.Marker, t.ScopeId + " " + t.View + " 写入精确字符串 1");
                c.Advance();
            }
            var hiddenDoc = Load(c);
            Eq<string?>(null, hiddenDoc.Error, "20 条托管记录仍满足 v2 不变量");
            Eq(20, hiddenDoc.Document.Records.Count, "每个场景/视图各有独立账本记录");
            True(hiddenDoc.Document.Records.All(r => r.State == ContextMenuLedgerStates.Hidden), "全部 hidden");
            True(targets.All(t => hiddenDoc.Document.Records.Any(r => string.Equals(r.Target.IdentityKey, t.IdentityKey, StringComparison.OrdinalIgnoreCase))), "账本保留每个精确目标与视图");
            var hiddenScan = c.Svc.Scan();
            Eq(20, hiddenScan.ManagedHiddenCount, "全部回读为 managed-hidden");
            Eq(0, hiddenScan.HideableSourceCount, "托管后不再提供重复隐藏");
            foreach (var t in targets)
            {
                var st = Source(hiddenScan, t);
                Eq(ContextMenuSourceState.ManagedHidden, st.State, t.ScopeId + " " + t.View + " 托管隐藏");
                True(st.CanRestore && !st.CanHide, "仅显示恢复按钮");
                var restored = c.Svc.RestoreCurrentUser(t.ScopeId, t.View, "ScopeVerb");
                True(restored.Ok, t.ScopeId + " " + t.View + " 恢复：" + restored.Message);
                Eq<string?>(null, c.World.Find(t)!.Marker, t.ScopeId + " " + t.View + " 仅移除本工具值");
                c.Advance();
            }
            var after = Load(c);
            Eq<string?>(null, after.Error, "全部恢复后的账本合法");
            Eq(0, after.Document.Records.Count, "恢复后不再保留账本归属");
            Eq(20, c.Writer.SetCalls, "每个场景/视图各调用一次写入器");
            Eq(20, c.Writer.DeleteCalls, "每个场景/视图各调用一次删除器");
        });

        await Run("右键菜单：HKLM、Shell 扩展、特殊动词、不完整读取只读；未知 scope/坏 view/key 拒绝且 writer=0", () =>
        {
            var c = new Ctx();
            var hklm = c.World.Add("drive", ContextMenuRegistryView.Registry64, "MachineOnly", "机器磁盘项", hive: ContextMenuHive.HKLM);
            var com = c.World.Add("files", ContextMenuRegistryView.Registry64, "SomeHandler", "Shell 扩展处理器", kind: ContextMenuSourceKind.ShellExtension);
            var special = c.World.Add("desktop", ContextMenuRegistryView.Registry64, "SubMenu", "带子菜单动词", ordinary: false, unsupported: "存在 SubCommands（子菜单），只读");
            var broken = c.World.Add("folder", ContextMenuRegistryView.Registry32, "Broken", "读取不完整动词", readError: "模拟拒绝访问");
            var scan = c.Svc.Scan();
            var hkState = Source(scan, hklm);
            Eq(ContextMenuSourceState.ReadOnly, hkState.State, "HKLM 普通直接动词仅只读");
            False(hkState.CanHide || hkState.CanRestore, "HKLM 不显示写入/恢复按钮");
            Contains(hkState.StatusText, "HKLM", "解释机器来源只读");
            var exState = Source(scan, com);
            Eq(ContextMenuSourceState.ReadOnly, exState.State, "Shell 扩展仅只读");
            False(exState.CanHide || exState.CanRestore, "COM 处理器不提供写入或恢复");
            Contains(exState.StatusText, "Shell 扩展只读", "解释不加载处理器");
            var subState = Source(scan, special);
            Eq(ContextMenuSourceState.ReadOnly, subState.State, "子菜单/委托等特殊动词只读");
            False(subState.CanHide || subState.CanRestore, "特殊动词不提供操作");
            Contains(subState.StatusText, "SubCommands", "保留特殊原因说明");
            var brokenState = Source(scan, broken);
            Eq(ContextMenuSourceState.Incomplete, brokenState.State, "读取不完整仅诊断");
            False(brokenState.CanHide || brokenState.CanRestore, "不完整来源不可操作");
            Eq(0, c.Writer.SetCalls, "只读扫描不调用写入器");
            Eq(0, c.Writer.DeleteCalls, "只读扫描不调用删除器");
            Eq(0, Load(c).Document.Records.Count, "只读扫描不产生账本记录");

            // 操作接口只构造 HKCU 目标：同 scope/key 仅有 HKLM 时找不到用户来源，不能借同名键写到 HKLM。
            False(c.Svc.HideCurrentUser("drive", ContextMenuRegistryView.Registry64, "MachineOnly").Ok, "HKLM 同名键不可隐藏");
            False(c.Svc.RestoreCurrentUser("drive", ContextMenuRegistryView.Registry64, "MachineOnly").Ok, "HKLM 同名键不可恢复");
            False(c.Svc.ArchiveRecord("drive", ContextMenuRegistryView.Registry64, "MachineOnly", confirm: true).Ok, "HKLM 同名键不可归档");
            False(c.Svc.HideCurrentUser("desktop", ContextMenuRegistryView.Registry64, "SubMenu").Ok, "特殊动词禁止隐藏");
            False(c.Svc.HideCurrentUser("folder", ContextMenuRegistryView.Registry32, "Broken").Ok, "不完整回读禁止隐藏");
            Eq(0, c.Writer.SetCalls, "HKLM/COM/子菜单/不完整来源未调用写入器");
            Eq(0, c.Writer.DeleteCalls, "未调用删除器");
            Eq(0, Load(c).Document.Records.Count, "被拒操作不写账本");

            foreach (var scopeId in new[] { "", "not-a-scope", "HKLM" })
            {
                False(c.Svc.HideCurrentUser(scopeId, ContextMenuRegistryView.Registry64, "Whatever").Ok, "未知 scope 隐藏拒绝：" + scopeId);
                False(c.Svc.RestoreCurrentUser(scopeId, ContextMenuRegistryView.Registry64, "Whatever").Ok, "未知 scope 恢复拒绝：" + scopeId);
                False(c.Svc.ArchiveRecord(scopeId, ContextMenuRegistryView.Registry64, "Whatever", confirm: true).Ok, "未知 scope 归档拒绝：" + scopeId);
            }
            var badView = (ContextMenuRegistryView)99;
            False(c.Svc.HideCurrentUser("desktop", badView, "SubMenu").Ok, "非法枚举视图拒绝");
            False(c.Svc.RestoreCurrentUser("desktop", badView, "SubMenu").Ok, "非法视图恢复拒绝");
            foreach (var key in new[] { "", "..", "a/b", "a\u0001b", new string('x', 256) })
            {
                False(c.Svc.HideCurrentUser("drive", ContextMenuRegistryView.Registry64, key).Ok, "非法键名隐藏拒绝");
                False(c.Svc.RestoreCurrentUser("drive", ContextMenuRegistryView.Registry64, key).Ok, "非法键名恢复拒绝");
            }
            Eq(0, c.Writer.SetCalls, "未知 scope/坏 view/key 全部在写入器之前拒绝");
            Eq(0, c.Writer.DeleteCalls, "未知 scope/坏 view/key 不调用删除器");
            Eq(0, Load(c).Document.Records.Count, "非法参数请求不产生账本记录");
            Eq<string?>(null, c.World.Find(hklm)!.Marker, "HKLM 值未被改动");
        });

        await Run("右键菜单：账本 Commit hidden 写入器跟进异常不覆盖外部值", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "隐藏成功");
            c.Writer.DeleteOverrideMarker = "external";
            c.Advance();
            var r = c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha");
            False(r.Ok, "回读变别家值不能称恢复成功");
            Eq("external", c.World.Find(t)!.Marker, "不覆盖外部值");
            Eq(ContextMenuLedgerStates.NeedsAttention, Load(c).Document.Records.Single().State, "标记 needsAttention");
            var archived = c.Svc.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Alpha", confirm: true);
            True(archived.Ok, "needsAttention 允许人工确认后仅归档");
            Eq("external", c.World.Find(t)!.Marker, "归档也不改注册表");
        });

        await Run("右键菜单：查询筛选区分只读与漂移、类型与搜索", () =>
        {
            var c = new Ctx();
            var a = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            c.World.Add("files", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具", "1");
            var scan = c.Svc.Scan();
            Eq(2, scan.Groups.Count, "两个条目");
            var foreign = ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(State: ContextMenuStateFilter.ForeignMarked));
            Eq(1, foreign.MatchedSourceCount, "已有外部标记仅归 ForeignMarked");
            Eq("Beta", foreign.Groups.Single().KeyName, "外部标记条目");
            var action = ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(State: ContextMenuStateFilter.Actionable));
            Eq(1, action.MatchedSourceCount, "仅 Alpha 可隐藏");
            var search = ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(SearchText: "Alpha"));
            Eq(1, search.Groups.Count, "按名称搜索");
            Eq(1, ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(Kind: ContextMenuKindFilter.ShellExtension)).MatchedSourceCount == 0 ? 1 : 0, "无 shell 扩展");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "隐藏 Alpha");
            c.World.Mark(a, null);
            scan = c.Svc.Scan();
            Eq(ContextMenuSourceState.Drifted, scan.Groups.Single(g => g.KeyName == "Alpha").Sources.Single().State, "Alpha 值消失为 Drifted");
            var drifted = ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(State: ContextMenuStateFilter.Drifted));
            Eq(1, drifted.MatchedSourceCount, "Drifted 筛出 Alpha");
            Eq("Alpha", drifted.Groups.Single().KeyName, "漂移条目");
            Eq(0, ContextMenuInventory.Query(scan.Groups, new ContextMenuQuery(State: ContextMenuStateFilter.ReadOnly)).MatchedSourceCount, "ReadOnly 不应混入 Drifted");
        });

        await Run("右键菜单：v2 合法状态/非法不变量/旧版 v1 兼容（纯编解码）", () =>
        {
            var c = new Ctx();
            c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            c.Svc.Scan();
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "生成 hidden");
            var hidden = Load(c).Document;
            var round = ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(hidden), true);
            Eq<string?>(null, round.Error, "真实 hidden 可回读");
            Eq(ContextMenuLedgerStates.Hidden, round.Document.Records.Single().State, "hidden 状态");

            var missingFp = CloneDoc(hidden); missingFp.Records[0].Fingerprint = null;
            Reject(missingFp, "v2 缺少基线指纹");
            var inverted = CloneDoc(hidden); inverted.Records[0].RecordedAt = inverted.Records[0].UpdatedAt.AddSeconds(1);
            Reject(inverted, "recordedAt 晚于 updatedAt");
            var recFuture = CloneDoc(hidden); recFuture.Records[0].UpdatedAt = recFuture.UpdatedAt.AddSeconds(1);
            Reject(recFuture, "记录晚于账本更新时间");
            var hiddenConfirmed = CloneDoc(hidden); hiddenConfirmed.Records[0].ConfirmedFingerprint = Hex;
            Reject(hiddenConfirmed, "hidden 不应含确认指纹");

            var prepared = CloneDoc(hidden);
            prepared.Records[0].State = ContextMenuLedgerStates.HidePrepared;
            prepared.Records[0].HiddenAt = null;
            prepared.Records[0].ConfirmedFingerprint = null;
            prepared.Records[0].UpdatedAt = prepared.Records[0].RecordedAt;
            prepared.UpdatedAt = prepared.Records[0].UpdatedAt;
            Eq<string?>(null, ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(prepared), true).Error, "合法 hidePrepared 接受");
            var preparedHiddenAt = CloneDoc(prepared); var ts = prepared.Records[0].RecordedAt; preparedHiddenAt.Records[0].HiddenAt = ts;
            Reject(preparedHiddenAt, "hidePrepared 不应含 hiddenAt");
            var preparedConfirmed = CloneDoc(prepared); preparedConfirmed.Records[0].ConfirmedFingerprint = Hex;
            Reject(preparedConfirmed, "hidePrepared 不应含确认指纹");

            var v1Text = "{\"version\":1,\"entries\":[{\"scope\":\"files\",\"keyName\":\"Legacy\",\"valueName\":\"LegacyDisable\",\"value\":\"1\",\"hiddenAt\":\"2026-01-01T00:00:00.0000000+00:00\"}]}";
            var v1 = ContextMenuLedgerCodec.ParseUser(Encoding.UTF8.GetBytes(v1Text), true);
            Eq<string?>(null, v1.Error, "旧版 v1 不受 v2 不变量误拒");
            True(v1.WasV1, "识别旧版");
            Eq("v1", v1.Document.Records.Single().Origin, "迁移 Origin");
            Eq(ContextMenuRegistryView.Registry64, v1.Document.Records.Single().Target.View, "64 位视图");
            // 转成 v2 回存时迁移产生的文档必须有至少为 1 的 revision，才是可独立回读的合法基线。
            v1.Document.Revision = 1;
            var v1Round = ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(v1.Document), true);
            Eq<string?>(null, v1Round.Error, "v1 迁移记录以 revision>=1 规范化回存可接受");
            True(v1Round.Document.Records.Single().Fingerprint is null && v1Round.Document.Records.Single().HiddenAt.HasValue, "v1 回存保持无基线指纹与原 hiddenAt");
            var forgedV1 = CloneDoc(v1.Document); forgedV1.Records[0].Fingerprint = Hex;
            Reject(forgedV1, "v1 不得伪造基线指纹", "不应伪造指纹");
            var v1Prepared = CloneDoc(v1.Document); v1Prepared.Records[0].State = ContextMenuLedgerStates.RestorePrepared;
            Reject(v1Prepared, "v1 restorePrepared 必须有确认指纹");
            var v1BadTime = CloneDoc(v1.Document); v1BadTime.UpdatedAt = v1BadTime.Records[0].HiddenAt!.Value.AddSeconds(1); v1BadTime.Records[0].UpdatedAt = v1BadTime.UpdatedAt;
            Reject(v1BadTime, "v1 hidden 三个时间需一致");
        });

        await Run("右键菜单：真实生成的 restorePrepared / needsAttention 满足 v2 不变量", () =>
        {
            var a = new Ctx(); a.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            a.Svc.Scan(); True(a.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "准备隐藏");
            a.Writer.ThrowDelete = true; a.Advance();
            var failed = a.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha");
            False(failed.Ok, "删除抛异常不得成功");
            var restored = Load(a); Eq<string?>(null, restored.Error, "restorePrepared 持久化可读");
            Eq(ContextMenuLedgerStates.RestorePrepared, restored.Document.Records.Single().State, "保留 restorePrepared");
            var rt = ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(restored.Document), true); Eq<string?>(null, rt.Error, "restorePrepared 接受");
            var reconciled = a.Svc.ReconcileLedger();
            True(reconciled.Ok, "显式整理账本成功");
            var afterReconcile = Load(a); Eq<string?>(null, afterReconcile.Error, "整理后账本可读");
            Eq(ContextMenuLedgerStates.NeedsAttention, afterReconcile.Document.Records.Single().State, "仍存在精确 1 仅标 needsAttention");
            Eq("1", a.World.Find(a.World.Keys.Values.Single().Target)!.Marker, "整理不修改注册表");

            var b = new Ctx(); b.World.Add("files", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            b.Svc.Scan(); True(b.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Beta").Ok, "准备隐藏");
            b.Writer.DeleteOverrideMarker = "2"; b.Advance();
            var drift = b.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Beta"); False(drift.Ok, "回读变 2 不可成功");
            var attention = Load(b); Eq<string?>(null, attention.Error, "needsAttention 持久化可读");
            Eq(ContextMenuLedgerStates.NeedsAttention, attention.Document.Records.Single().State, "保留 needsAttention");
            Eq<string?>(null, ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(attention.Document), true).Error, "needsAttention 接受");
        });

        await Run("右键菜单：注入时钟回拨仍生成满足不变量的账本", () =>
        {
            var c = new Ctx();
            var a = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            var b = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            c.Svc.Scan();
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "T 时刻隐藏 Alpha");
            c.Now = c.Now.AddHours(-3); // 模拟 NTP/手动校时回拨。
            True(c.Svc.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "回拨后隐藏 Beta 不倒退时间");
            True(c.Svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "回拨后恢复 Alpha");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "回拨后账本仍满足 v2 不变量");
            Eq(1, loaded.Document.Records.Count, "仅剩 Beta 记录");
            Eq(c.World.Find(b)!.Target.IdentityKey, loaded.Document.Records[0].Target.IdentityKey, "Beta 保留");
            Eq("1", c.World.Find(b)!.Marker, "Beta 仍隐藏");
            Eq<string?>(null, c.World.Find(a)!.Marker, "Alpha 已恢复");
        });

        await Run("右键菜单：扫描严格只读，旧版 v1 不建锁/备份/不改写字节", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "classroomkit-cm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "context-menu-ledger.json");
            var raw = Encoding.UTF8.GetBytes("{\"version\":1,\"entries\":[{\"scope\":\"files\",\"keyName\":\"Legacy\",\"valueName\":\"LegacyDisable\",\"value\":\"1\",\"hiddenAt\":\"2026-01-01T00:00:00.0000000+00:00\"}]}");
            File.WriteAllBytes(path, raw);
            var inner = new ContextMenuLedgerFileStore(path);
            var spy = new SpyLedger(inner);
            var world = new ContextMenuWorld(); world.Add("files", ContextMenuRegistryView.Registry64, "Legacy", "旧账本项", "1");
            var svc = new ContextMenuService(new FakeReader(world), new FakeWriter(world), spy, () => T0);
            var scan = svc.Scan();
            True(scan.LedgerUsable && scan.LedgerError is null, "只读加载旧账本可用");
            Eq(0, spy.LockCalls, "扫描不 AcquireLock");
            Eq(0, spy.SaveCalls, "扫描不 Save");
            Eq(0, spy.BackupCalls, "扫描不 BackupV1");
            False(File.Exists(inner.LockPath), "扫描不创建锁文件");
            False(File.Exists(inner.BackupPath), "扫描不创建备份");
            True(File.ReadAllBytes(path).AsSpan().SequenceEqual(raw), "旧账本字节保持不变");
            var status = scan.Groups.Single().Sources.Single();
            Eq(ContextMenuSourceState.ManagedHidden, status.State, "v1 精确 1 显示为需额外确认的旧版隐藏");
            True(status.NeedsLegacyConfirm, "恢复旧版必须确认旧版风险");
        });

        await Run("右键菜单：只读 Scan 不推进写时钟，校准回拨后首次 Hide 使用真实当前时间", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            c.Svc.Scan();
            c.Now = T0.AddHours(6);
            var scan = c.Svc.Scan();
            Eq(c.Now, scan.ScannedAt, "Scan 时间戳反映本次观测时刻");
            False(File.Exists(Path.Combine(c.Dir, "context-menu-ledger.json")), "只读扫描不创建账本");
            c.Now = T0; // 模拟系统时间被校准回早先时刻。
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "回拨后首次隐藏成功");
            Eq("1", c.World.Find(t)!.Marker, "仅添加精确标记");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "账本可解析");
            var rec = loaded.Document.Records.Single();
            Eq(T0, rec.RecordedAt, "仅 Scan 不得污染 RecordedAt");
            Eq(T0, rec.HiddenAt, "仅 Scan 不得污染 HiddenAt");
            Eq(T0, rec.UpdatedAt, "仅 Scan 不得污染记录 UpdatedAt");
            Eq(T0, loaded.Document.UpdatedAt, "仅 Scan 不得污染文档 UpdatedAt");
        });

        await Run("右键菜单：新实例时钟回拨后 Hide 成功且全部时间满足旧账本地板", () =>
        {
            var c = new Ctx();
            c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            var beta = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "首实例 T0 隐藏 Alpha");
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
            True(fresh.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "新实例回拨后隐藏 Beta 成功");
            Eq("1", c.World.Find(beta)!.Marker, "Beta 标记已写");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "跨实例回拨账本仍合法");
            var betaRec = loaded.Document.Records.Single(r => r.Target.KeyName == "Beta");
            True(betaRec.RecordedAt >= T0 && betaRec.HiddenAt >= T0 && betaRec.UpdatedAt >= T0, "Beta 时间不低于旧账本地板");
            Eq(2, loaded.Document.Records.Count, "Alpha 与 Beta 均保留");
        });

        await Run("右键菜单：新实例回拨整理 hidePrepared 只提交账本且时间不倒退", () =>
        {
            var c = new Ctx();
            var t = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "先建立隐藏");
            var loaded0 = Load(c);
            var doc = CloneDoc(loaded0.Document);
            var rec = doc.Records.Single();
            rec.State = ContextMenuLedgerStates.HidePrepared; rec.HiddenAt = null; rec.UpdatedAt = rec.RecordedAt;
            var raw = ContextMenuLedgerCodec.Serialize(doc);
            Eq<string?>(null, ContextMenuLedgerCodec.ParseUser(raw, true).Error, "构造的中断状态可读");
            File.WriteAllBytes(Path.Combine(c.Dir, "context-menu-ledger.json"), raw);
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
            True(fresh.ReconcileLedger().Ok, "新实例回拨后整理成功");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "整理后的账本可解析");
            var rec1 = loaded.Document.Records.Single();
            Eq(ContextMenuLedgerStates.Hidden, rec1.State, "精确回读提交 hidden");
            True(rec1.HiddenAt >= T0 && rec1.UpdatedAt >= T0 && loaded.Document.UpdatedAt >= T0, "整理时间不回退");
            Eq("1", c.World.Find(t)!.Marker, "整理账本不改注册表");
        });

        await Run("右键菜单：v1 迁移遇新实例回拨仍成功且保留旧 hiddenAt", () =>
        {
            var c = new Ctx();
            c.World.Add("files", ContextMenuRegistryView.Registry64, "Legacy", "旧账本项", "1");
            var beta = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            var v1Time = T0.AddHours(-2);
            WriteV1(c, "Legacy", v1Time);
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-6));
            True(fresh.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "回拨后隐藏 Beta 触发 v1 迁移成功");
            Eq("1", c.World.Find(beta)!.Marker, "Beta 已写标记");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "迁移后 v2 账本可解析");
            False(loaded.WasV1, "已持久化为 v2");
            Eq(2, loaded.Document.Records.Count, "迁移保留旧记录并添加新记录");
            var legacyRec = loaded.Document.Records.Single(r => r.Target.KeyName == "Legacy");
            var betaRec = loaded.Document.Records.Single(r => r.Target.KeyName == "Beta");
            Eq("v1", legacyRec.Origin, "旧记录来源保留");
            Eq(v1Time, legacyRec.HiddenAt, "旧 hiddenAt 不丢失");
            Eq("v2", betaRec.Origin, "新记录为 v2");
            True(betaRec.RecordedAt >= v1Time && betaRec.HiddenAt >= v1Time && betaRec.UpdatedAt >= v1Time, "新记录不低于旧账本地板");
            True(loaded.Document.UpdatedAt >= v1Time, "迁移文档时间不低于旧 hiddenAt");
        });

        await Run("右键菜单：新实例回拨后 Hide 失败回滚仍保持单调时间与合法 pending", () =>
        {
            foreach (var mode in new[] { "false", "throw" })
            {
                var c = new Ctx();
                c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
                var beta = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
                True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "先隐藏 Alpha");
                var oldRevision = Load(c).Document.Revision;
                if (mode == "false") c.Writer.ReturnSet = false; else c.Writer.ThrowSet = true;
                var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
                False(fresh.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, mode + " 失败不得谎报成功");
                Eq<string?>(null, c.World.Find(beta)!.Marker, "Beta 未写标记");
                var loaded = Load(c); Eq<string?>(null, loaded.Error, "回滚后的账本可解析");
                Eq("hidden", loaded.Document.Records.Single().State, "仅 Alpha 保留 hidden");
                True(loaded.Document.Revision > oldRevision, "回滚仍推进 revision");
                True(loaded.Document.UpdatedAt >= T0, "回滚文档时间不低于旧账本地板");
            }
        });

        await Run("右键菜单：新实例回拨后 Hide 写入结果不确定只标 needsAttention", () =>
        {
            var c = new Ctx();
            c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            var beta = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "先隐藏 Alpha");
            c.Writer.ReturnSet = false; c.Writer.WriteEvenOnSetFailure = true;
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
            False(fresh.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "写入器报告失败不得谎报成功");
            Eq("1", c.World.Find(beta)!.Marker, "模拟注册表实际已有标记");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "needsAttention 账本可解析");
            var betaRec = loaded.Document.Records.Single(r => r.Target.KeyName == "Beta");
            Eq(ContextMenuLedgerStates.NeedsAttention, betaRec.State, "结果不确定保留归属等待人工处理");
            True(betaRec.UpdatedAt >= T0 && loaded.Document.UpdatedAt >= T0, "needsAttention 时间不倒退");
            Eq("hidden", loaded.Document.Records.Single(r => r.Target.KeyName == "Alpha").State, "Alpha 归属不变");
        });

        await Run("右键菜单：新实例回拨后 Restore 清理账本时间不倒退", () =>
        {
            var c = new Ctx();
            var alpha = c.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            True(c.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "先隐藏 Alpha");
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
            True(fresh.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "回拨后恢复成功");
            Eq<string?>(null, c.World.Find(alpha)!.Marker, "仅删本工具标记");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "恢复后账本可解析");
            Eq(0, loaded.Document.Records.Count, "恢复后账本清理");
            True(loaded.Document.UpdatedAt >= T0, "清理文档时间不低于旧账本地板");
        });

        await Run("右键菜单：新实例回拨后 Restore 漂移只标 needsAttention 不盲删", () =>
        {
            var c = new Ctx();
            var beta = c.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            True(c.Svc.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "先隐藏 Beta");
            c.Writer.DeleteOverrideMarker = "2";
            var fresh = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => T0.AddHours(-3));
            False(fresh.RestoreCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "回读漂移不得成功");
            Eq("2", c.World.Find(beta)!.Marker, "外部值保持原样");
            var loaded = Load(c); Eq<string?>(null, loaded.Error, "needsAttention 账本可解析");
            var rec = loaded.Document.Records.Single();
            Eq(ContextMenuLedgerStates.NeedsAttention, rec.State, "保留归属并等待人工诊断");
            True(rec.UpdatedAt >= T0 && loaded.Document.UpdatedAt >= T0, "needsAttention 时间不倒退");
        });

        await Run("右键菜单：新实例回拨后 Archive 孤立/needsAttention 仅归档账本", () =>
        {
            var orphanCtx = new Ctx();
            var alpha = orphanCtx.World.Add("files", ContextMenuRegistryView.Registry64, "Alpha", "Alpha 工具");
            True(orphanCtx.Svc.HideCurrentUser("files", ContextMenuRegistryView.Registry64, "Alpha").Ok, "建立旧隐藏");
            orphanCtx.World.Remove(alpha);
            var orphanFresh = new ContextMenuService(orphanCtx.Reader, orphanCtx.Writer, orphanCtx.FileStore, () => T0.AddHours(-3));
            var setBefore = orphanCtx.Writer.SetCalls; var deleteBefore = orphanCtx.Writer.DeleteCalls;
            True(orphanFresh.ArchiveRecord("files", ContextMenuRegistryView.Registry64, "Alpha", confirm: true).Ok, "归档孤立账本成功");
            var orphanLoaded = Load(orphanCtx); Eq<string?>(null, orphanLoaded.Error, "归档后账本可解析");
            Eq(0, orphanLoaded.Document.Records.Count, "记录移除");
            True(orphanLoaded.Document.UpdatedAt >= T0, "归档文档时间不倒退");
            Eq(setBefore, orphanCtx.Writer.SetCalls, "归档不调用 Set");
            Eq(deleteBefore, orphanCtx.Writer.DeleteCalls, "归档不调用 Delete");

            var attentionCtx = new Ctx();
            attentionCtx.World.Add("folder", ContextMenuRegistryView.Registry64, "Beta", "Beta 工具");
            True(attentionCtx.Svc.HideCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "建立旧隐藏");
            attentionCtx.Writer.DeleteOverrideMarker = "2";
            var attentionFresh = new ContextMenuService(attentionCtx.Reader, attentionCtx.Writer, attentionCtx.FileStore, () => T0.AddHours(-3));
            False(attentionFresh.RestoreCurrentUser("folder", ContextMenuRegistryView.Registry64, "Beta").Ok, "制造 needsAttention");
            var setBefore2 = attentionCtx.Writer.SetCalls; var deleteBefore2 = attentionCtx.Writer.DeleteCalls;
            var evenEarlier = new ContextMenuService(attentionCtx.Reader, attentionCtx.Writer, attentionCtx.FileStore, () => T0.AddHours(-5));
            True(evenEarlier.ArchiveRecord("folder", ContextMenuRegistryView.Registry64, "Beta", confirm: true).Ok, "归档 needsAttention 账本成功");
            var attentionLoaded = Load(attentionCtx); Eq<string?>(null, attentionLoaded.Error, "归档后账本可解析");
            Eq(0, attentionLoaded.Document.Records.Count, "记录移除");
            True(attentionLoaded.Document.UpdatedAt >= T0, "归档文档时间不倒退");
            Eq(setBefore2, attentionCtx.Writer.SetCalls, "归档不调用 Set");
            Eq(deleteBefore2, attentionCtx.Writer.DeleteCalls, "归档不调用 Delete");
        });

        await Run("右键菜单：应用内确认文案含动作/目标/规范路径/影响，Gate 取消零写且确认只交付一次", () =>
        {
            var target = new ContextMenuTarget("files", ContextMenuHive.HKCU, ContextMenuRegistryView.Registry64, "Alpha");
            var expectedPath = ContextMenuPaths.ShellKeyPath(target);
            foreach (var action in new[] { ContextMenuWriteAction.Hide, ContextMenuWriteAction.Restore, ContextMenuWriteAction.ArchiveLedger })
            {
                var prompt = ContextMenuActionConfirmation.Build(action, target, false, null, "普通未标记");
                foreach (var expected in new[] { ContextMenuActionConfirmation.ActionLabel(action), "HKCU", "64 位视图", target.ScopeTitle, "条目键=Alpha", expectedPath, "影响范围", "取消", "取消不会调用写入器" })
                    Contains(prompt, expected, action + " 的确认文案");
                if (action != ContextMenuWriteAction.ArchiveLedger) Contains(prompt, "LegacyDisable", "隐藏/恢复说明仅操作 LegacyDisable");
                if (action == ContextMenuWriteAction.ArchiveLedger) Contains(prompt, "不修改", "归档明确不改注册表");
            }
            True(ContextMenuActionConfirmation.ConfirmButtonText(ContextMenuWriteAction.Hide, false) != ContextMenuActionConfirmation.ConfirmButtonText(ContextMenuWriteAction.Restore, false), "确认按钮随动作变化");
            True(ContextMenuActionConfirmation.ConfirmButtonText(ContextMenuWriteAction.Hide, true).Contains("再次确认"), "二次确认按钮文案不同");
            var controlPrompt = ContextMenuActionConfirmation.Build(ContextMenuWriteAction.Hide, target with { KeyName = "Bad\u0007Name" });
            False(controlPrompt.Contains('\u0007'), "提示不得保留控制字符");
            Contains(controlPrompt, "Bad Name", "规范路径使用清洗后的键名");
            var hklmPrompt = ContextMenuActionConfirmation.Build(ContextMenuWriteAction.Hide, target with { Hive = ContextMenuHive.HKLM });
            Contains(hklmPrompt, "拒绝执行", "非当前用户提示不会承诺可写");
            False(hklmPrompt.Contains("影响范围（仅当前用户）"), "HKLM 不得被称为仅当前用户可写");

            var executed = new List<ContextMenuPendingAction>();
            bool DispatchConfirmed(ContextMenuActionGate g)
            {
                if (!g.TryConfirm(out var req)) return false;
                executed.Add(req);
                return g.Complete(ContextMenuActionResult.Success("ok")) is null;
            }
            var gate = new ContextMenuActionGate();
            True(gate.TryRequest(ContextMenuWriteAction.Hide, target, "可隐藏", out var requested), "可生成待确认请求");
            False(gate.IsBusy, "等待确认不算执行中");
            Eq(0, executed.Count, "仅请求待确认时绝不执行");
            False(gate.TryRequest(ContextMenuWriteAction.Restore, target, null, out _), "已有待确认时拒绝叠加请求");
            gate.Cancel();
            Eq(0, executed.Count, "取消不执行");
            True(gate.Pending is null && !gate.IsBusyOrPending, "取消清空待确认");
            False(DispatchConfirmed(gate), "取消后不能确认旧请求");
            Eq(0, executed.Count, "取消后确认仍零执行");

            True(gate.TryRequest(ContextMenuWriteAction.Hide, target, "可隐藏", out _), "重新请求隐藏");
            Eq(0, executed.Count, "用户确认前仍不执行");
            True(DispatchConfirmed(gate), "隐藏首次确认后可以执行并完成");
            Eq(1, executed.Count, "确认后恰好执行一次");
            Eq(ContextMenuWriteAction.Hide, executed[0].Action, "确认为 Hide 而非其他动作");
            Eq("Alpha", executed[0].Target.KeyName, "保留精确目标");
            False(DispatchConfirmed(gate), "同一确认不能再次消费");
            Eq(1, executed.Count, "确认不可重放");

            True(gate.TryRequest(ContextMenuWriteAction.Restore, target, null, out _), "新请求从头开始");
            True(gate.TryConfirm(out var firstPhase), "取出已确认请求");
            var phase1 = gate.Complete(new ContextMenuActionResult(false, "需要旧版权限确认", NeedsConfirmation: true, ConfirmLegacyV1: true));
            True(phase1 is not null && phase1.CoreGuard && phase1.ConfirmLegacyV1 && !phase1.ConfirmDrift, "旧版确认保留");
            Eq(target.IdentityKey, phase1!.Target.IdentityKey, "二次确认仍是同一目标");
            Contains(phase1.Prompt, "需要旧版权限确认", "二次确认展示 Core 提示");
            True(gate.TryConfirm(out var secondPhase), "二次确认可被消费");
            True(secondPhase.ConfirmLegacyV1 && !secondPhase.ConfirmDrift, "第二轮保留前轮已确认的 Legacy 标记");
            var phase2 = gate.Complete(new ContextMenuActionResult(false, "需要漂移确认", NeedsConfirmation: true, ConfirmDrift: true));
            True(phase2 is not null && phase2.CoreGuard && phase2.ConfirmLegacyV1 && phase2.ConfirmDrift, "两阶段风险标志累计而非互相覆盖");
            gate.Cancel();
            Eq(1, executed.Count, "二次取消不执行；executed 仍仅包含先前显式确认的 Hide");
            True(gate.TryRequest(ContextMenuWriteAction.Hide, target, null, out var fresh), "完成/取消后可重新请求");
            True(!fresh.CoreGuard && !fresh.ConfirmDrift && !fresh.ConfirmLegacyV1, "新请求不继承旧确认");
            gate.Cancel();

            var rejectGate = new ContextMenuActionGate();
            False(rejectGate.TryRequest(ContextMenuWriteAction.Hide, target with { Hive = ContextMenuHive.HKLM }, null, out _), "HKLM 永远不进入写请求");
            False(rejectGate.TryRequest(ContextMenuWriteAction.Hide, target with { KeyName = ".." }, null, out _), "无效键名拒绝");
            False(rejectGate.TryRequest(ContextMenuWriteAction.Hide, target with { ScopeId = "unknown" }, null, out _), "未知场景拒绝");
            False(rejectGate.TryRequest((ContextMenuWriteAction)99, target, null, out _), "非法动作拒绝");
            True(rejectGate.Pending is null && !rejectGate.IsBusyOrPending, "被拒绝的请求不残留");
        });

        await Run("右键菜单：真实 Core v1 恢复累计 legacy+drift 确认到成功，首次/二次取消零写", () =>
        {
            var c = new Ctx();
            var legacy = c.World.Add("files", ContextMenuRegistryView.Registry64, "Legacy", "旧账本项", "1");
            WriteV1(c, "Legacy", T0.AddHours(-2));
            var ledgerPath = Path.Combine(c.Dir, "context-menu-ledger.json");
            var originalBytes = File.ReadAllBytes(ledgerPath);
            var svc = new ContextMenuService(c.Reader, c.Writer, c.FileStore, () => c.Now);
            var target = new ContextMenuTarget("files", ContextMenuHive.HKCU, ContextMenuRegistryView.Registry64, "Legacy");
            var gate = new ContextMenuActionGate();

            // 首次应用内确认前取消：不调用服务、不改注册表、不改旧账本。
            True(gate.TryRequest(ContextMenuWriteAction.Restore, target, "旧账本隐藏", out _), "请求恢复旧账本项");
            gate.Cancel();
            Eq(0, c.Writer.SetCalls + c.Writer.DeleteCalls, "首次取消零写调用");
            True(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(originalBytes), "首次取消账本字节不变");
            False(gate.TryConfirm(out _), "首次取消后不可确认");

            // 首次确认只触发 Core 旧版风险提示；第二次应用内确认前取消：仍零写。
            True(gate.TryRequest(ContextMenuWriteAction.Restore, target, "旧账本隐藏", out _), "再次请求恢复");
            True(gate.TryConfirm(out var probe), "模拟用户首次确认");
            Eq(0, c.Writer.SetCalls + c.Writer.DeleteCalls, "确认动作本身不绕过 Core 写前检查");
            var firstCheck = svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Legacy", confirmLegacyV1: probe.ConfirmLegacyV1, confirmDrift: probe.ConfirmDrift);
            True(firstCheck.NeedsConfirmation && firstCheck.ConfirmLegacyV1 && !firstCheck.ConfirmDrift && !firstCheck.Ok, "Core 首次只请求旧版确认");
            var firstGuard = gate.Complete(firstCheck);
            True(firstGuard is not null && firstGuard.CoreGuard && firstGuard.ConfirmLegacyV1 && !firstGuard.ConfirmDrift, "Gate 保留旧版待确认");
            gate.Cancel();
            Eq(0, c.Writer.SetCalls + c.Writer.DeleteCalls, "二次取消零写调用");
            Eq("1", c.World.Find(legacy)!.Marker, "二次取消后注册表值原样");
            True(File.ReadAllBytes(ledgerPath).AsSpan().SequenceEqual(originalBytes), "二次取消旧账本字节不变");
            False(gate.TryConfirm(out _), "二次取消后不可确认");

            // 先经真实服务制造合法中断态：删除异常后 v1 记录停在 restorePrepared，注册表仍精确为 1。
            c.Writer.ThrowDelete = true;
            var setup = svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Legacy", confirmLegacyV1: true, confirmDrift: false);
            False(setup.Ok, "删除异常不得报告恢复成功");
            Eq(1, c.Writer.DeleteCalls, "中断准备阶段调用一次删除并失败");
            var loadedMid = Load(c); Eq<string?>(null, loadedMid.Error, "中断账本合法可读");
            var midRec = loadedMid.Document.Records.Single();
            Eq(ContextMenuLedgerStates.RestorePrepared, midRec.State, "合法保留 restorePrepared 等待再次确认");
            Eq("v1", midRec.Origin, "旧记录保留 v1 归属");
            Eq("1", c.World.Find(legacy)!.Marker, "删除失败不改外部值");
            c.Writer.ThrowDelete = false;
            c.Writer.DeleteCalls = 0;

            // 同一确认流程累计风险：首轮 Core 要求 legacy；第二轮已带 legacy，Core 又要求 drift；第三轮两项都带齐才执行删除成功。
            var executions = 0;
            True(gate.TryRequest(ContextMenuWriteAction.Restore, target, "旧账本隐藏", out _), "重新开始恢复流程");
            True(gate.TryConfirm(out var req1), "第一轮用户确认"); executions++;
            True(!req1.ConfirmLegacyV1 && !req1.ConfirmDrift, "新流程不继承此前确认");
            var res1 = svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Legacy", confirmLegacyV1: req1.ConfirmLegacyV1, confirmDrift: req1.ConfirmDrift);
            True(res1.NeedsConfirmation && res1.ConfirmLegacyV1 && !res1.ConfirmDrift, "第一轮 Core 只要求 legacy");
            var next1 = gate.Complete(res1);
            True(next1 is not null && next1.CoreGuard && next1.ConfirmLegacyV1 && !next1.ConfirmDrift, "Gate 传递首轮 legacy");
            Eq(0, c.Writer.DeleteCalls, "首轮仅检查不删除");

            True(gate.TryConfirm(out var req2), "第二轮用户确认"); executions++;
            True(req2.ConfirmLegacyV1 && !req2.ConfirmDrift, "第二轮携带已确认 legacy");
            var res2 = svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Legacy", confirmLegacyV1: req2.ConfirmLegacyV1, confirmDrift: req2.ConfirmDrift);
            True(res2.NeedsConfirmation && res2.ConfirmDrift && !res2.ConfirmLegacyV1 && !res2.Ok, "通过 legacy 检查后，restorePrepared 的 Core 又要求 drift");
            Eq(0, c.Writer.DeleteCalls, "第二轮仅检查 drift，不删除");
            Eq("1", c.World.Find(legacy)!.Marker, "等待再次确认时外部值不变");
            var next2 = gate.Complete(res2);
            True(next2 is not null && next2.CoreGuard && next2.ConfirmLegacyV1 && next2.ConfirmDrift, "Gate 累计 legacy 与 drift，不再交替循环");
            Eq(target.IdentityKey, next2!.Target.IdentityKey, "累计过程目标保持不变");

            True(gate.TryConfirm(out var req3), "第三轮用户确认"); executions++;
            True(req3.ConfirmLegacyV1 && req3.ConfirmDrift, "第三轮同时携带两项已确认风险");
            var res3 = svc.RestoreCurrentUser("files", ContextMenuRegistryView.Registry64, "Legacy", confirmLegacyV1: req3.ConfirmLegacyV1, confirmDrift: req3.ConfirmDrift);
            True(res3.Ok && !res3.NeedsConfirmation, "累计确认后恢复最终成功而非无限要求确认");
            Eq(1, c.Writer.DeleteCalls, "第三轮真正执行一次删除");
            True(gate.Complete(res3) is null && !gate.IsBusyOrPending, "成功后确认流程清空");
            Eq(3, executions, "恰好三轮显式确认，无自动重试");
            Eq<string?>(null, c.World.Find(legacy)!.Marker, "最终仅删除本工具写入的 LegacyDisable");
            Eq(0, c.Writer.SetCalls, "恢复全程从不写 LegacyDisable");
            var loadedFinal = Load(c); Eq<string?>(null, loadedFinal.Error, "最终账本可读");
            Eq(0, loadedFinal.Document.Records.Count, "最终清理本工具账本记录");
        });
    }

    private static void WriteV1(Ctx c, string keyName, DateTimeOffset hiddenAt)
    {
        var stamp = hiddenAt.ToString("O", CultureInfo.InvariantCulture);
        var raw = "{\"version\":1,\"entries\":[{\"scope\":\"files\",\"keyName\":\"" + keyName + "\",\"valueName\":\"LegacyDisable\",\"value\":\"1\",\"hiddenAt\":\"" + stamp + "\"}]}";
        File.WriteAllText(Path.Combine(c.Dir, "context-menu-ledger.json"), raw, new UTF8Encoding(false));
    }

    private static ContextMenuLedgerLoad Load(Ctx c) => c.FileStore.Load();

    private static ContextMenuSourceStatus Source(ContextMenuScanResult scan, ContextMenuTarget target) =>
        scan.Groups.SelectMany(g => g.Sources).Single(s => string.Equals(s.Source.Target.IdentityKey, target.IdentityKey, StringComparison.OrdinalIgnoreCase));

    private static ContextMenuLedgerDocument CloneDoc(ContextMenuLedgerDocument doc) =>
        ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(doc), true).Document;

    private static void Reject(ContextMenuLedgerDocument doc, string what, string expected = "不变量")
    {
        var loaded = ContextMenuLedgerCodec.ParseUser(ContextMenuLedgerCodec.Serialize(doc), true);
        True(loaded.Error is not null && loaded.Error.Contains(expected, StringComparison.Ordinal), what + " 应以包含“" + expected + "”的错误拒绝，实际：" + (loaded.Error ?? "<接受>"));
    }

    private sealed class Ctx
    {
        public readonly string Dir;
        public readonly ContextMenuWorld World = new();
        public readonly FakeReader Reader;
        public readonly FakeWriter Writer;
        public readonly ContextMenuLedgerFileStore FileStore;
        public readonly SpyLedger Store;
        public readonly ContextMenuService Svc;
        public DateTimeOffset Now = T0;

        public Ctx()
        {
            Dir = Path.Combine(Path.GetTempPath(), "classroomkit-cm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            Reader = new FakeReader(World);
            Writer = new FakeWriter(World);
            FileStore = new ContextMenuLedgerFileStore(Path.Combine(Dir, "context-menu-ledger.json"));
            Store = new SpyLedger(FileStore);
            Svc = new ContextMenuService(Reader, Writer, Store, () => Now);
        }

        public void Advance(int seconds = 1) => Now = Now.AddSeconds(seconds);
    }

    private sealed class ContextMenuWorld
    {
        public sealed class Entry
        {
            public required ContextMenuTarget Target { get; init; }
            public required string Display { get; init; }
            public ContextMenuSourceKind Kind { get; init; } = ContextMenuSourceKind.ClassicVerb;
            public bool Ordinary { get; init; } = true;
            public string? UnsupportedReason { get; init; }
            public string? ReadError { get; init; }
            public string? Marker { get; set; }
        }

        public readonly Dictionary<string, Entry> Keys = new(StringComparer.OrdinalIgnoreCase);

        public ContextMenuTarget Add(string scopeId, ContextMenuRegistryView view, string keyName, string display, string? marker = null,
            ContextMenuHive hive = ContextMenuHive.HKCU, ContextMenuSourceKind kind = ContextMenuSourceKind.ClassicVerb,
            bool ordinary = true, string? unsupported = null, string? readError = null)
        {
            var target = new ContextMenuTarget(scopeId, hive, view, keyName);
            Keys[target.IdentityKey] = new Entry
            {
                Target = target, Display = display, Marker = marker, Kind = kind, Ordinary = ordinary,
                UnsupportedReason = unsupported, ReadError = readError,
            };
            return target;
        }

        public Entry? Find(ContextMenuTarget target) => Keys.TryGetValue(target.IdentityKey, out var e) ? e : null;
        public void Mark(ContextMenuTarget target, string? marker) { var e = Find(target); if (e is not null) e.Marker = marker; }
        public void Remove(ContextMenuTarget target) => Keys.Remove(target.IdentityKey);

        public ContextMenuSource Build(Entry e)
        {
            var value = e.Marker is null ? null : new ContextMenuValue("String", e.Marker);
            var command = "\"C:\\Program Files\\Demo\\demo.exe\" --open";
            var ordinary = e.Ordinary && e.Kind == ContextMenuSourceKind.ClassicVerb;
            var baseline = new ContextMenuSource
            {
                Target = e.Target, Kind = e.Kind, DisplayName = e.Display,
                CommandText = command, HasCommand = true, CommandIsString = true,
                IsOrdinaryClassicVerb = ordinary, UnsupportedReason = e.UnsupportedReason,
                LegacyDisable = value, ReadError = e.ReadError,
            };
            var fingerprint = ContextMenuInventory.BuildFingerprint(baseline);
            return new ContextMenuSource
            {
                Target = e.Target, Kind = e.Kind, DisplayName = e.Display,
                CommandText = command, HasCommand = true, CommandIsString = true,
                IsOrdinaryClassicVerb = ordinary, UnsupportedReason = e.UnsupportedReason,
                LegacyDisable = value, ReadError = e.ReadError, Fingerprint = fingerprint,
            };
        }
    }

    private sealed class FakeReader : IContextMenuReader
    {
        private readonly ContextMenuWorld _world;
        public bool Incomplete { get; set; }
        public FakeReader(ContextMenuWorld world) => _world = world;
        public IReadOnlyList<ContextMenuRegistryView> AvailableViews { get; } = new[] { ContextMenuRegistryView.Registry64, ContextMenuRegistryView.Registry32 };
        public ContextMenuReadResult Read(ContextMenuHive hive, ContextMenuRegistryView view)
        {
            var sources = _world.Keys.Values.Where(e => e.Target.Hive == hive && e.Target.View == view).Select(_world.Build).ToList();
            var reads = ContextMenuScopes.All.Select(s => new ContextMenuScopeRead(s.Id, !Incomplete, Incomplete ? "模拟读取不完整" : null)).ToList();
            return new ContextMenuReadResult { Sources = sources, ScopeReads = reads };
        }
    }

    private sealed class FakeWriter : IContextMenuWriter
    {
        private readonly ContextMenuWorld _world;
        public bool ReturnSet = true, ReturnDelete = true, ThrowSet, ThrowDelete, ReportDeleteSuccessWhenMissing, RemoveEvenOnDeleteFailure;
        /// <summary>模拟“写入已落到注册表但写入器报告失败/异常”的外部状态，用于验证服务只标 needsAttention 而不谎报成功。</summary>
        public bool WriteEvenOnSetFailure;
        public string? DeleteOverrideMarker;
        public int SetCalls, DeleteCalls;
        public FakeWriter(ContextMenuWorld world) => _world = world;

        public bool SetLegacyDisable(ContextMenuTarget target, string value)
        {
            if (target.Hive != ContextMenuHive.HKCU) throw new InvalidOperationException("模拟写入器仅允许 HKCU");
            SetCalls++;
            if (ThrowSet) throw new IOException("模拟写入异常");
            if (!ReturnSet)
            {
                if (WriteEvenOnSetFailure)
                {
                    var failedEntry = _world.Find(target);
                    if (failedEntry is not null) failedEntry.Marker = value;
                }
                return false;
            }
            var e = _world.Find(target); if (e is null) return false;
            e.Marker = value; return true;
        }

        public bool DeleteLegacyDisable(ContextMenuTarget target)
        {
            if (target.Hive != ContextMenuHive.HKCU) throw new InvalidOperationException("模拟写入器仅允许 HKCU");
            DeleteCalls++;
            var e = _world.Find(target);
            if (ThrowDelete)
            {
                if (RemoveEvenOnDeleteFailure && e is not null) e.Marker = null;
                throw new IOException("模拟删除异常");
            }
            if (e is null) return ReportDeleteSuccessWhenMissing;
            if (e.Marker is null) return ReportDeleteSuccessWhenMissing;
            if (!ReturnDelete)
            {
                if (RemoveEvenOnDeleteFailure) e.Marker = null;
                return false;
            }
            if (DeleteOverrideMarker is not null) e.Marker = DeleteOverrideMarker; else e.Marker = null;
            return true;
        }
    }

    private sealed class SpyLedger : IContextMenuLedgerStore
    {
        private readonly ContextMenuLedgerFileStore _inner;
        public int LoadCalls, LockCalls, SaveCalls, BackupCalls;
        public SpyLedger(ContextMenuLedgerFileStore inner) => _inner = inner;
        public ContextMenuLedgerLoad Load() { LoadCalls++; return _inner.Load(); }
        public void BackupV1(byte[] raw) { BackupCalls++; _inner.BackupV1(raw); }
        public void Save(ContextMenuLedgerDocument document) { SaveCalls++; _inner.Save(document); }
        public IDisposable AcquireLock() { LockCalls++; return _inner.AcquireLock(); }
    }
}
