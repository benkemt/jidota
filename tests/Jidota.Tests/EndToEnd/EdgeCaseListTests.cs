using System.Reflection;
using System.Text.RegularExpressions;
using Jidota.Tests.Agents;
using Jidota.Tests.Hosts;
using Jidota.Tests.Jobs;
using Jidota.Tests.Poller;
using Jidota.Tests.Web;

namespace Jidota.Tests.EndToEnd;

// Ticket 44: every row of the three edge-case tables of ARCHITECTURE.md §11 ("Caught at validation", "Caught before the side
// effect", "Runtime") has the tests that assert its behaviour. Most were written by tickets 22–32; this list names them, so a
// row added to §11 without a test, or a test renamed or removed, fails here. The tests themselves run in the same suite.
[Trait("Category", "Unit")]
public sealed partial class EdgeCaseListTests
{
    private static (Type Class, string Method) T(Type type, string method) => (type, method);

    /// <summary>The first cell of each row, as written in §11, and the tests that assert its Behaviour cell.</summary>
    private static readonly Dictionary<string, (Type Class, string Method)[]> Tests = new()
    {
        // --- Caught at validation — nothing is written ---------------------------------------------------------------------
        ["Ready ticket with no `id` in its first yaml block, or malformed yaml"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.No_id_goes_to_Needs_human_with_invalid_ticket_yaml)),
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.Invalid_yaml_goes_to_Needs_human_with_invalid_ticket_yaml)),
            T(typeof(SchedulerIntegrationTests), nameof(SchedulerIntegrationTests.Invalid_yaml_and_unknown_dependency_go_to_Needs_human_with_no_job)),
        ],
        ["`depends_on` naming no ticket of the spec"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.Unknown_dependency_goes_to_Needs_human_with_the_unknown_id)),
            T(typeof(SchedulerIntegrationTests), nameof(SchedulerIntegrationTests.Invalid_yaml_and_unknown_dependency_go_to_Needs_human_with_no_job)),
        ],
        ["`[HUMAN]` ticket set to Ready"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.A_HUMAN_ticket_at_Ready_is_ignored)),
            T(typeof(SchedulerIntegrationTests), nameof(SchedulerIntegrationTests.HUMAN_spec_closed_and_waiting_tickets_are_left_as_they_are)),
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.A_HUMAN_dependency_not_Done_waits)),
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.A_dependency_is_Done_by_its_Status_only)),
        ],
        ["Spec issue (yaml `child_specs`) in the Project"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.A_spec_issue_at_Ready_is_never_started)),
            T(typeof(StatusMappingTests), nameof(StatusMappingTests.A_spec_is_In_Progress_at_its_first_started_ticket_and_Done_only_when_all_are_Done)),
            T(typeof(FeatureCriteriaTests), nameof(FeatureCriteriaTests.The_Status_follows_its_job_until_Done_for_tickets_of_two_repositories_in_one_Project)),
        ],
        ["Closed issue with Status Ready"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.A_closed_issue_at_Ready_is_ignored_even_with_invalid_yaml)),
        ],
        ["`approve` on a job not in needs-human, `rework` on a job not in needs-human / blocked / pr"] =
        [
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Approve_of_a_build_job_is_exit_3)),
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Rework_of_a_build_job_is_exit_3_and_writes_nothing)),
            T(typeof(LocalApiTests), nameof(LocalApiTests.Each_case_of_an_action_has_the_status_of_the_table_and_says_which_case_it_is)),
        ],
        ["`rework` or `approve` while a run of the job is active"] =
        [
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Rework_while_a_run_is_active_is_exit_3)),
        ],
        ["Manual `run` of a ticket not Ready or with a dependency not Done"] =
        [
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Run_of_a_Todo_ticket_is_not_eligible_exit_4)),
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Run_of_a_ticket_with_a_dependency_not_Done_is_exit_4_with_the_dependencies)),
            T(typeof(LocalApiTests), nameof(LocalApiTests.Not_eligible_returns_the_dependencies_and_their_Status)),
        ],

        // --- Caught before the side effect ---------------------------------------------------------------------------------
        ["`code_repo` cannot be cloned (no access, unknown host)"] =
        [
            T(typeof(JobCreationTests), nameof(JobCreationTests.A_code_repo_that_cannot_be_cloned_sets_the_ticket_to_Needs_human_with_the_cause_and_no_job_branch)),
            T(typeof(JobCreationTests), nameof(JobCreationTests.Unknown_host_code_repo_sets_the_ticket_to_Needs_human_and_creates_no_job)),
        ],
        ["`start_branch` missing on `origin`"] =
        [
            T(typeof(JobCreationTests), nameof(JobCreationTests.A_start_branch_missing_on_origin_sets_the_ticket_to_Needs_human_and_creates_no_job)),
        ],
        ["The worktree folder of a new job already exists on disk (no job of the database owns it)"] =
        [
            T(typeof(JobCreationTests), nameof(JobCreationTests.A_worktree_folder_no_job_owns_creates_no_job_is_left_untouched_and_sets_Needs_human_with_its_path)),
        ],
        ["Touches overlap an open job of the same repository, or no free slot"] =
        [
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.The_same_path_in_the_same_repository_is_busy)),
            T(typeof(SchedulerRulesTests), nameof(SchedulerRulesTests.Three_running_jobs_in_two_repositories_make_the_ticket_busy)),
            T(typeof(SchedulerIntegrationTests), nameof(SchedulerIntegrationTests.Overlapping_touches_in_one_repository_never_run_together_another_repository_does)),
            T(typeof(InvariantTests), nameof(InvariantTests.Invariant_08_ten_Ready_tickets_with_overlapping_touches_never_run_two_open_together_nor_more_than_3)),
        ],
        ["A ticket Ready again while its job is open"] =
        [
            T(typeof(PollerTests), nameof(PollerTests.A_ticket_set_to_Ready_while_its_job_is_open_is_put_back_and_not_started_again)),
        ],
        ["Status changed by hand on a ticket with an open job"] =
        [
            T(typeof(PollerTests), nameof(PollerTests.Status_changed_by_hand_to_Todo_on_a_running_job_is_put_back_to_In_Progress_with_a_Warning)),
            T(typeof(InvariantTests), nameof(InvariantTests.Invariant_01_only_jidota_writes_the_Status_of_an_open_job_and_Done_only_after_the_PR_is_merged)),
        ],

        // --- Runtime -------------------------------------------------------------------------------------------------------
        ["Filling the worktree fails (`git reset --hard` after `git worktree add --no-checkout`: disk full, path too long, file locked)"] =
        [
            T(typeof(JobCreationTests), nameof(JobCreationTests.A_fill_failure_sends_the_job_to_needs_human_with_the_git_message_and_no_run_starts)),
        ],
        ["Agent wrote no file or a malformed first line"] =
        [
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_reviewer_that_writes_no_file_is_sent_back_once_then_the_job_goes_to_needs_human)),
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_malformed_build_md_sends_the_builder_back_once_then_needs_human)),
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_missing_decision_md_sends_the_approver_back_once_and_a_valid_one_routes)),
        ],
        ["Run timeout or budget"] =
        [
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_hanging_builder_past_the_run_duration_is_restarted_once_then_needs_human)),
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_budget_run_is_restarted_once_then_needs_human)),
        ],
        ["Quota or auth"] =
        [
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.Pause_on_quota_keeps_the_job_at_its_stage_and_starts_the_cut_run_again_at_resetsAt)),
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.Pause_on_auth_lasts_until_resume_and_the_clock_alone_never_ends_it)),
        ],
        ["Permission denied"] =
        [
            T(typeof(AgentStagesTests), nameof(AgentStagesTests.A_denied_permission_sends_the_job_to_needs_human_with_the_tool_and_its_input)),
        ],
        ["`jidota` crashes during a run"] =
        [
            T(typeof(RecoveryTests), nameof(RecoveryTests.Killed_during_a_hang_run_the_run_ends_crashed_and_restarts_once_then_a_second_crash_is_needs_human)),
        ],
        ["Push rejected"] =
        [
            T(typeof(PrDeliveryTests), nameof(PrDeliveryTests.A_rejected_push_sends_the_job_to_needs_human_with_draft_PR_failed)),
        ],
        ["An open PR already exists for the branch"] =
        [
            T(typeof(PrDeliveryTests), nameof(PrDeliveryTests.A_second_delivery_updates_the_PR_instead_of_opening_another)),
            T(typeof(InvariantTests), nameof(InvariantTests.Invariant_02_only_job_branches_are_pushed_never_with_force_and_every_PR_is_a_draft)),
        ],
        ["PR closed without merge"] =
        [
            T(typeof(PollerTests), nameof(PollerTests.PR_closed_without_merge_job_needs_human_with_the_reason)),
        ],
        ["PR merged"] =
        [
            T(typeof(PollerTests), nameof(PollerTests.PR_merged_job_done_merge_commit_stored_Status_Done_and_spec_Done_with_its_last_ticket)),
            T(typeof(PollerTests), nameof(PollerTests.PR_merged_with_another_ticket_not_Done_leaves_the_spec_In_Progress_and_the_dependent_starts_at_the_next_poll)),
        ],
        // Not detected: the human asks for a rework of the job at pr, which runs whatever the slots.
        ["PR in conflict with its start branch"] =
        [
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Rework_of_a_pr_job_runs_even_with_every_slot_taken_and_puts_its_ticket_back_to_In_Progress)),
        ],
        ["`cancel` during a run"] =
        [
            T(typeof(HumanActionsTests), nameof(HumanActionsTests.Cancel_during_a_run_kills_it_closes_the_PR_removes_the_worktree_and_keeps_the_branch)),
            T(typeof(AgentLauncherTests), nameof(AgentLauncherTests.Cancelling_kills_the_tree_and_ends_cancelled)),
        ],
        ["`jidota stop` during runs"] =
        [
            T(typeof(RecoveryTests), nameof(RecoveryTests.Drain_stop_lets_the_run_finish_starts_no_next_run_nor_job_exits_and_the_next_start_carries_on)),
            T(typeof(FeatureCriteriaTests), nameof(FeatureCriteriaTests.Jidota_stop_never_interrupts_a_run_and_the_job_carries_on_at_the_next_start)),
        ],
        ["ADO PR description over 4000 characters"] =
        [
            T(typeof(PrDeliveryDescriptionTests), nameof(PrDeliveryDescriptionTests.A_long_description_sent_to_Azure_DevOps_is_cut_to_4000_characters_with_the_pointer)),
            T(typeof(AzureDevOpsHostTests), nameof(AzureDevOpsHostTests.A_4500_character_body_becomes_4000_characters_at_most_ending_with_the_pointer)),
        ],
    };

    private static readonly string[] Tables = ["Caught at validation — nothing is written", "Caught before the side effect", "Runtime"];

    /// <summary>The first cell of every row of the three tables of §11, read from ARCHITECTURE.md.</summary>
    private static List<string> Rows()
    {
        var text = File.ReadAllText(Path.Combine(PluginSkillsTests.RepositoryRoot(), "ARCHITECTURE.md")).Replace("\r\n", "\n");
        var section = text[text.IndexOf("\n## 11. Edge cases\n", StringComparison.Ordinal)..text.IndexOf("\n## 12. Invariants\n", StringComparison.Ordinal)];
        var rows = new List<string>();
        foreach (var table in Tables)
        {
            var start = section.IndexOf($"\n### {table}\n", StringComparison.Ordinal);
            Assert.True(start >= 0, $"§11 has no table \"{table}\"");
            var end = section.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
            var lines = section[start..(end < 0 ? section.Length : end)].Split('\n').Where(l => l.StartsWith('|')).Skip(2);
            rows.AddRange(lines.Select(l => FirstCell().Match(l).Groups[1].Value.Trim()));
        }
        return rows;
    }

    // The first cell: up to the first "|" that is not inside a code span (a cell may hold `a | b`).
    [GeneratedRegex(@"^\|((?:`[^`]*`|[^|`])*)\|")]
    private static partial Regex FirstCell();

    [Fact]
    public void Every_edge_case_row_of_section_11_has_its_tests()
    {
        var rows = Rows();
        Assert.Equal(28, rows.Count);
        Assert.Empty(rows.Except(Tests.Keys));
        Assert.Empty(Tests.Keys.Except(rows));
    }

    [Fact]
    public void Every_test_named_by_the_list_is_a_test_of_the_suite()
    {
        foreach (var (row, tests) in Tests)
        {
            Assert.NotEmpty(tests);
            foreach (var (type, method) in tests)
            {
                var test = type.GetMethod(method, BindingFlags.Public | BindingFlags.Instance);
                Assert.True(test?.GetCustomAttribute<FactAttribute>() is not null, $"{row}: {type.Name}.{method} is not a test");
                // In the pipeline run: a Category, and not Manual.
                var categories = type.CustomAttributes.Where(a => a.AttributeType == typeof(TraitAttribute))
                    .Select(a => (string)a.ConstructorArguments[1].Value!).ToList();
                Assert.True(categories.Count == 1 && categories[0] != "Manual", $"{row}: {type.Name} is in {string.Join(", ", categories)}");
            }
        }
    }
}
