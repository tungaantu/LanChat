using LanChat.Core.Model;
using LanChat.Core.Storage;
using LanChat.Core.Util;

namespace LanChat.Core.Engine;

public sealed partial class ChatNode
{
    public Task<string> CreateGroupAsync(string name, string? description, byte[]? avatar, IEnumerable<string> memberUids) =>
        CreateGroupAsync(name, description, avatar, memberUids, []);

    /// <summary>
    /// <paramref name="employeeIds"/>: people who haven't installed LanChat yet. Someone already known with that ID
    /// is added now; the rest join automatically when a PC with that employee ID appears.
    /// </summary>
    public Task<string> CreateGroupAsync(string name, string? description, byte[]? avatar, IEnumerable<string> memberUids,
        IEnumerable<string> employeeIds) => Task.Run(() =>
    {
        var emp = employeeIds.Select(e => e.Trim()).Where(e => e.Length is > 0 and <= 32)
            .DistinctBy(GroupState.NormEmp).ToList();
        var byEmp = emp.Count == 0 ? [] : FindByEmployeeIds(emp);
        memberUids = memberUids.Concat(byEmp.Values);
        emp.RemoveAll(e => byEmp.ContainsKey(GroupState.NormEmp(e)));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Group name is required");
        var conv = "g:" + Ids.NewId();
        var members = new List<GroupMemberEntry> { new() { Card = MyCard, Admin = true } };
        foreach (var uid in memberUids.Distinct().Where(u => u != MyUid))
            if (Db.GetCard(uid) is { } card) members.Add(new GroupMemberEntry { Card = card });
        var state = new GroupState { Name = name.Trim(), Description = description, Avatar = avatar, Members = members,
            Pending = emp.Count > 0 ? emp : null };
        if (emp.Count > 0) _hasEmpInvites = true;
        Db.EnsureConversation(conv, ConvKind.Group, null, Ids.NowMs());
        AuthorEvent(conv, EventKind.GroupCreate,
            new EventPayload { Name = state.Name, Description = description, Avatar = avatar, Snapshot = state },
            members.Select(m => m.Card.Uid));
        return conv;
    });

    public Task AddMembersAsync(string conv, IEnumerable<string> uids) => Task.Run(() =>
    {
        var st = RequireAdmin(conv);
        var next = st.Clone();
        var cards = new List<ProfileCard>();
        foreach (var uid in uids.Distinct())
        {
            if (st.IsActive(uid) || Db.GetCard(uid) is not { } card) continue;
            cards.Add(card);
            var e = next.Find(uid);
            if (e is null) next.Members.Add(new GroupMemberEntry { Card = card });
            else { e.Active = true; e.Admin = false; e.RemovedTs = 0; e.Card = card; }
            next.Resolve(card.EmpId);
        }
        if (cards.Count == 0) return;
        AuthorEvent(conv, EventKind.MemberAdd,
            new EventPayload { Uids = cards.Select(c => c.Uid).ToArray(), Cards = cards, Snapshot = next },
            next.Members.Where(m => m.Active).Select(m => m.Card.Uid));
    });

    public Task RemoveMemberAsync(string conv, string uid) => Task.Run(() =>
    {
        var st = RequireAdmin(conv);
        if (!st.IsActive(uid) || uid == MyUid) return;
        // The removed member is still a recipient so they learn they were removed.
        AuthorEvent(conv, EventKind.MemberRemove, new EventPayload { Uids = [uid] },
            st.Members.Where(m => m.Active).Select(m => m.Card.Uid));
    });

    public Task SetAdminAsync(string conv, string uid, bool admin) => Task.Run(() =>
    {
        var st = RequireAdmin(conv);
        if (!st.IsActive(uid)) return;
        AuthorEvent(conv, EventKind.AdminSet, new EventPayload { Uids = [uid], Admin = admin });
    });

    public Task LeaveGroupAsync(string conv) => Task.Run(() =>
    {
        var st = DeriveGroup(conv) ?? throw new InvalidOperationException("group not found");
        if (!st.IsActive(MyUid)) return;
        AuthorEvent(conv, EventKind.MemberLeave, new EventPayload(), st.Members.Where(m => m.Active).Select(m => m.Card.Uid));
    });

    public Task UpdateGroupAsync(string conv, string name, string? description, byte[]? avatar, bool avatarChanged) => Task.Run(() =>
    {
        RequireAdmin(conv);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Group name is required");
        AuthorEvent(conv, EventKind.GroupUpdate, new EventPayload
        {
            Name = name.Trim(),
            Description = description ?? "",
            Avatar = avatarChanged ? avatar : null,
            AvatarSet = avatarChanged ? true : null,
        });
    });

    // ───────────── invites by employee ID ─────────────

    private volatile bool _hasEmpInvites = true;

    /// <summary>Known people (not me, not blocked) by normalised employee ID.</summary>
    private Dictionary<string, string> FindByEmployeeIds(IEnumerable<string> ids)
    {
        var want = ids.Select(GroupState.NormEmp).ToHashSet();
        var found = new Dictionary<string, List<string>>();
        foreach (var p in Db.GetPeers())
            if (p.Uid != MyUid && !p.Blocked && p.Card.EmpId is { } e && want.Contains(GroupState.NormEmp(e)) && p.Card.Verify() &&
                !EmpStatus(p.Uid, e).Replaced)
            {
                var k = GroupState.NormEmp(e);
                if (!found.TryGetValue(k, out var l)) found[k] = l = [];
                l.Add(p.Uid);
            }
        // Two PCs claiming one employee ID: an admin has to pick the right one by hand.
        foreach (var (k, l) in found.Where(f => f.Value.Count > 1)) Log.Warn($"employee ID {k} is used by {l.Count} PCs; not adding automatically");
        return found.Where(f => f.Value.Count == 1).ToDictionary(f => f.Key, f => f.Value[0]);
    }

    /// <summary>Employee IDs still waiting to join this group.</summary>
    public IReadOnlyList<string> PendingEmployeeIds(string conv) => DeriveGroup(conv)?.Pending ?? [];

    /// <summary>Adds people whose employee ID a group I administer is waiting for.</summary>
    private void ResolveEmployeeInvites()
    {
        var any = false;
        foreach (var c in Db.GetConversations().Where(c => c.Kind == ConvKind.Group))
        {
            var st = DeriveGroup(c.Id);
            if (st?.Pending is not { Count: > 0 } pending || !st.IsAdmin(MyUid)) continue;
            any = true;
            var found = FindByEmployeeIds(pending).Values.Where(u => !st.IsActive(u)).ToList();
            if (found.Count == 0) continue;
            Log.Info($"group {c.Id[..10]}: adding {found.Count} invited by employee ID");
            AddMembersAsync(c.Id, found).Wait();
        }
        _hasEmpInvites = any;
    }

    private GroupState RequireAdmin(string conv)
    {
        var st = DeriveGroup(conv) ?? throw new InvalidOperationException("group not found");
        if (!st.IsAdmin(MyUid)) throw new InvalidOperationException("Only group admins can do that.");
        return st;
    }

    internal bool IsGroupAdmin(string conv, string uid) =>
        Db.GetMembers(conv).Any(m => m.Uid == uid && m.Active && m.Admin);

    /// <summary>
    /// Rebuilds group state by replaying decryptable control events in (ts, author, seq) order.
    /// The first decryptable event must carry a snapshot (GroupCreate for founders, MemberAdd for
    /// later members); every later op is applied only if its author was authorised at that point,
    /// so all nodes converge on the same membership even with concurrent admin actions.
    /// </summary>
    internal GroupState? DeriveGroup(string conv)
    {
        GroupState? st = null;
        foreach (var row in Db.GetControlMessages(conv))
        {
            var p = Decode(row);
            if (p is null) continue;
            if (st is null)
            {
                if (p.Snapshot is null) continue;
                st = p.Snapshot.Clone();
                st.Members = st.Members.Where(m => m.Card.Verify()).ToList();
                if (row.Kind == EventKind.GroupCreate && st.Find(row.Author) is { } creator)
                {
                    creator.Admin = true;
                    creator.Active = true;
                }
                continue;
            }

            var admin = st.IsAdmin(row.Author);
            switch (row.Kind)
            {
                case EventKind.GroupUpdate when admin:
                    if (p.Name is not null) st.Name = p.Name;
                    if (p.Description is not null) st.Description = p.Description.Length == 0 ? null : p.Description;
                    if (p.AvatarSet == true) st.Avatar = p.Avatar;
                    break;
                case EventKind.MemberAdd when admin:
                    foreach (var card in p.Cards ?? [])
                    {
                        if (!card.Verify()) continue;
                        var e = st.Find(card.Uid);
                        if (e is null) st.Members.Add(new GroupMemberEntry { Card = card });
                        else { e.Active = true; e.Admin = false; e.RemovedTs = 0; if (card.Ver >= e.Card.Ver) e.Card = card; }
                        st.Resolve(card.EmpId);
                    }
                    break;
                case EventKind.MemberRemove when admin:
                    foreach (var uid in p.Uids ?? [])
                        if (st.Find(uid) is { Active: true } e) { e.Active = false; e.Admin = false; e.RemovedTs = row.Ts; }
                    break;
                case EventKind.MemberLeave:
                    if (st.Find(row.Author) is { Active: true } leaver)
                    {
                        leaver.Active = false;
                        leaver.Admin = false;
                        leaver.RemovedTs = row.Ts;
                        // Never leave a group without an admin: promote the longest-standing member.
                        if (!st.Members.Any(m => m.Active && m.Admin) && st.Members.FirstOrDefault(m => m.Active) is { } heir)
                            heir.Admin = true;
                    }
                    break;
                case EventKind.AdminSet when admin:
                    foreach (var uid in p.Uids ?? [])
                        if (st.Find(uid) is { Active: true } e) e.Admin = p.Admin == true;
                    break;
            }
        }
        return st;
    }

    internal void RecomputeGroup(string conv)
    {
        var st = DeriveGroup(conv);
        if (st is null) return;
        Db.UpdateConvMeta(conv, st.Name, st.Description, st.Avatar);
        foreach (var m in st.Members.Where(m => m.Card.Uid != MyUid))
            Db.UpsertCard(m.Card);
        Db.ReplaceMembers(conv, st.Members.Select(m => new MemberRow(conv, m.Card.Uid, m.Admin, m.Active, m.RemovedTs)));
        Db.SetLeft(conv, !st.IsActive(MyUid));
    }
}
