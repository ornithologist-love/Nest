using OpenMind.MindView;

namespace OpenMind.ViewModels;

internal sealed record StarterTemplate(string Name, string Category, string Description, string Markdown,
    MapArrangement Arrangement, MapPalette Palette, BranchLine Line);

public partial class MainWindowViewModel
{
    internal static IReadOnlyList<StarterTemplate> StarterTemplates { get; } =
    [
        new("产品方案", "产品与项目", "场景、目标、功能、交付计划", ProductPlanTemplateMarkdown, MapArrangement.BothSides, MapPalette.Ocean, BranchLine.Curve),
        new("项目路线图", "产品与项目", "里程碑、依赖与风险", """
            # 项目路线图
            ## 立项
            ### 目标与范围
            ### 关键干系人
            ## 设计
            ### 方案评审
            ### 样例验证
            ## 实施
            ### 任务与负责人
            ### 外部依赖
            ## 发布
            ### 验收条件
            ### 回滚计划
            """, MapArrangement.Right, MapPalette.Forest, BranchLine.RoundedElbow),
        new("工作分解", "产品与项目", "按交付物分解工作和验收", """
            # 工作分解
            ## 规划
            ### 范围与资源
            ## 执行
            ### 交付物一
            ### 交付物二
            ## 验收
            ### 检查项
            ### 交接与归档
            """, MapArrangement.Down, MapPalette.Indigo, BranchLine.Elbow),
        new("会议纪要", "协作与决策", "议题、结论与行动项", MeetingNotesTemplateMarkdown, MapArrangement.Right, MapPalette.Rainbow, BranchLine.RoundedFold),
        new("决策分析", "协作与决策", "选项、取舍与决定", """
            # 决策分析
            ## 问题
            ### 背景与约束
            ## 选项 A
            ### 收益
            ### 成本与风险
            ## 选项 B
            ### 收益
            ### 成本与风险
            ## 决定
            ### 依据与下一步
            """, MapArrangement.BothSides, MapPalette.Clay, BranchLine.RoundedElbow),
        new("迭代复盘", "协作与决策", "回顾成效、问题与改进", """
            # 迭代复盘
            ## 做得好
            ### 保留的做法
            ## 遇到的问题
            ### 影响与原因
            ## 下轮改进
            ### 改进项
            ### 负责人及检查日期
            """, MapArrangement.Right, MapPalette.Sunset, BranchLine.Curve),
        new("学习笔记", "学习与创作", "概念、资料、案例与复盘", StudyNotesTemplateMarkdown, MapArrangement.BothSides, MapPalette.Forest, BranchLine.Curve),
        new("读书笔记", "学习与创作", "观点、证据、疑问与应用", """
            # 读书笔记
            ## 核心观点
            ### 关键论点
            ## 证据与摘录
            ### 来源和页码
            ## 质疑与联想
            ### 有待验证的问题
            ## 实践应用
            ### 可以试做的一件事
            """, MapArrangement.Right, MapPalette.Pastel, BranchLine.RoundedFold),
        new("头脑风暴", "学习与创作", "先发散，再排序和验证", """
            # 头脑风暴
            ## 要解决的问题
            ## 可能的想法
            ### 想法一
            ### 想法二
            ### 想法三
            ## 评估与排序
            ### 影响与成本
            ## 下一步实验
            """, MapArrangement.BothSides, MapPalette.Rainbow, BranchLine.Dashed),
    ];

    internal Task CreateTemplateAsync(StarterTemplate template) =>
        RunFileOperationAsync(() => ApplyStarterTemplateAsync(template.Name, template.Markdown, template));
}
