// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using AIHelper.Models;

namespace AIHelper.Services
{
    /// <summary>
    /// AI 标签页的空闲状态快照，用于评估是否应自动关闭并释放内存
    /// </summary>
    public sealed class AiTabIdleState
    {
        public string PlatformId { get; set; }

        /// <summary>
        /// 是否为当前正在显示的 AI 标签（处于浏览器模式时所有 AI 标签均视为非当前）
        /// </summary>
        public bool IsCurrent { get; set; }

        /// <summary>
        /// 是否存在正在执行的任务（宿主注入/提交/粘贴/上传/批量生图/页面预设，或页面正在生成回复）
        /// </summary>
        public bool HasRunningTask { get; set; }

        /// <summary>
        /// 该标签最后一次活跃时间（UTC）
        /// </summary>
        public DateTime LastActivityUtc { get; set; }
    }

    /// <summary>
    /// AI 标签页自动关闭与释放策略（纯逻辑，便于单元测试）
    /// </summary>
    public static class AiTabLifecyclePolicy
    {
        /// <summary>
        /// 校验关闭时长配置值是否合法：-1（不关闭）、0（立即关闭）或正整数分钟数
        /// </summary>
        public static bool IsValidCloseMinutes(int minutes)
        {
            return minutes >= AppSettings.TabCloseNever;
        }

        /// <summary>
        /// 将异常负值规范化为不关闭（-1）
        /// </summary>
        public static int NormalizeCloseMinutes(int minutes)
        {
            return minutes < AppSettings.TabCloseNever ? AppSettings.TabCloseNever : minutes;
        }

        /// <summary>
        /// 判断单个 AI 标签在当前时刻是否满足关闭并释放条件
        /// </summary>
        public static bool ShouldCloseTab(
            AiTabIdleState tab,
            DateTime nowUtc,
            int inactiveTabCloseMinutes,
            int allTabsCloseMinutes,
            bool isMainWindowVisible)
        {
            if (tab == null || tab.HasRunningTask)
            {
                return false;
            }

            int inactiveMinutes = NormalizeCloseMinutes(inactiveTabCloseMinutes);
            int allMinutes = NormalizeCloseMinutes(allTabsCloseMinutes);

            TimeSpan idle = nowUtc > tab.LastActivityUtc ? nowUtc - tab.LastActivityUtc : TimeSpan.Zero;

            // 1. 非当前 AI 标签关闭规则（默认 30 分钟；0 = 立即关闭；-1 = 不关闭）
            if (!tab.IsCurrent)
            {
                if (inactiveMinutes == AppSettings.TabCloseImmediately)
                {
                    return true;
                }
                if (inactiveMinutes > 0 && idle >= TimeSpan.FromMinutes(inactiveMinutes))
                {
                    return true;
                }
            }

            // 2. 所有 AI 标签关闭规则（默认 60 分钟；0 = 立即关闭；-1 = 不关闭）
            if (allMinutes == AppSettings.TabCloseImmediately)
            {
                // 非当前标签立即关闭；当前标签在主窗口隐藏后立即关闭，避免在用户正查看时闪退
                return !tab.IsCurrent || !isMainWindowVisible;
            }
            if (allMinutes > 0 && idle >= TimeSpan.FromMinutes(allMinutes))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 筛选出所有满足自动关闭条件的标签 PlatformId
        /// </summary>
        public static List<string> SelectTabsToClose(
            IEnumerable<AiTabIdleState> tabs,
            DateTime nowUtc,
            int inactiveTabCloseMinutes,
            int allTabsCloseMinutes,
            bool isMainWindowVisible)
        {
            var result = new List<string>();
            if (tabs == null) return result;

            foreach (var tab in tabs)
            {
                if (tab == null || string.IsNullOrEmpty(tab.PlatformId)) continue;
                if (ShouldCloseTab(tab, nowUtc, inactiveTabCloseMinutes, allTabsCloseMinutes, isMainWindowVisible))
                {
                    result.Add(tab.PlatformId);
                }
            }

            return result;
        }
    }
}
