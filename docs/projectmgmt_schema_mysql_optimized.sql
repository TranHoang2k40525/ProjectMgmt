-- =============================================================================
-- PROJECTMGMT - MYSQL 8.0 SCHEMA TOÀN DIỆN (ĐỒNG BỘ HIỆN TRẠNG 2026-12-07)
-- Tổng cộng: 72 bảng hiện hữu trong DB + 1 bảng EF Migration AiDocumentChunk (= 73 bảng nghiệp vụ) + 4 SQL Views + 2 Triggers
-- Kết hợp: IdentityExperience + Planning + DeliveryIntelligence (gồm AiConversationSession,
-- MemoryEntry, AiDocumentChunk RAG, BWM-TOPSIS, CP-SAT Allocation, Workspace & Spec Hub)
-- =============================================================================
CREATE DATABASE IF NOT EXISTS `projectmgmt` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
USE `projectmgmt`;
SET FOREIGN_KEY_CHECKS = 0;

-- Table: `acceptancecriteria`
CREATE TABLE `acceptancecriteria` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL COMMENT 'SỬA: cho phép gắn mọi loại issue, không chỉ Story (ví dụ JSON ở Mục 5.9.8 sinh AC cho Sub-task)',
  `Content` text NOT NULL COMMENT 'Given-When-Then hoặc gạch đầu dòng',
  `IsMet` tinyint(1) NOT NULL DEFAULT '0',
  `MetBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `MetAt` datetime(6) DEFAULT NULL,
  `OrderIndex` int NOT NULL DEFAULT '0',
  `Source` varchar(20) NOT NULL DEFAULT 'Manual' COMMENT 'AI / Manual - đánh giá độ tin cậy gợi ý AI',
  `AiGenerationLogId` char(36) DEFAULT NULL COMMENT 'XMOD: truy vết AC này do request AI nào sinh',
  `WasEditedAfterAi` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'BỔ SUNG: nhãn huấn luyện - AC do AI sinh có bị sửa không',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AcceptanceCriteria_Issue` (`IssueId`,`OrderIndex`),
  KEY `IX_AcceptanceCriteria_Source` (`Source`,`CreatedAt`),
  FULLTEXT KEY `FT_AcceptanceCriteria_Content` (`Content`),
  CONSTRAINT `FK_AcceptanceCriteria_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_AcceptanceCriteria_Source` CHECK ((`Source` in (_utf8mb4'AI',_utf8mb4'Manual')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Tiêu chí nghiệm thu, tick được từng dòng cho Definition of Done';

-- Table: `activitylog`
CREATE TABLE `activitylog` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `UserId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. NULL = do hệ thống/AI thực hiện',
  `Action` varchar(60) NOT NULL COMMENT 'Created / StatusChanged / AssigneeChanged / AiBreakdownApplied...',
  `FieldName` varchar(80) DEFAULT NULL,
  `OldValue` text,
  `NewValue` text,
  `Detail` json DEFAULT NULL COMMENT 'Payload đầy đủ dạng JSON, query được bằng JSON_EXTRACT',
  `Source` varchar(20) NOT NULL DEFAULT 'User' COMMENT 'User / System / AI - phân biệt để báo cáo AI',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_ActivityLog_Issue` (`IssueId`,`CreatedAt`),
  KEY `IX_ActivityLog_Action` (`Action`,`CreatedAt`) COMMENT 'Báo cáo tỉ lệ sửa nội dung AI sinh',
  KEY `IX_ActivityLog_User_Created` (`UserId`,`CreatedAt`),
  KEY `IX_ActivityLog_Source_Created` (`Source`,`CreatedAt`),
  KEY `IX_ActivityLog_CreatedAt` (`CreatedAt`),
  CONSTRAINT `FK_ActivityLog_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_ActivityLog_Source` CHECK ((`Source` in (_utf8mb4'User',_utf8mb4'System',_utf8mb4'AI')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Nhật ký thay đổi tự động - sinh qua IActivityLogService';

-- Table: `aiassignmentcandidate`
CREATE TABLE `aiassignmentcandidate` (
  `Id` char(36) NOT NULL,
  `RunId` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL COMMENT 'XMOD -> Issue.Id',
  `CandidateUserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `Rank` int NOT NULL COMMENT '1 = gợi ý tốt nhất',
  `TotalScore` decimal(9,6) NOT NULL,
  `LoadBalanceScore` decimal(9,6) DEFAULT NULL COMMENT 'Càng ít point đang gánh, điểm càng cao',
  `SkillMatchScore` decimal(9,6) DEFAULT NULL COMMENT 'Khớp IssueRequiredSkill với UserSkill',
  `HistoryScore` decimal(9,6) DEFAULT NULL COMMENT 'Từng làm task tương tự (component/label) và làm tốt',
  `CapacityScore` decimal(9,6) DEFAULT NULL COMMENT 'Còn dư capacity trong sprint',
  `IsColdStart` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'TRUE = user chưa có log task, điểm tính từ UserProfile/UserSkill thay vì lịch sử',
  `FeatureSnapshot` json NOT NULL COMMENT 'TOÀN BỘ feature thô tại thời điểm chạy: open_points, in_progress_count, capacity, skill_levels, avg_cycle_time... KHÔNG ĐƯỢC tính lại khi train, nếu không sẽ data leakage',
  `Explanation` varchar(1000) DEFAULT NULL COMMENT 'Câu giải thích hiển thị cho PM',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiAssignmentCandidate` (`RunId`,`IssueId`,`CandidateUserId`),
  KEY `IX_AiAssignmentCandidate_Issue` (`IssueId`,`Rank`),
  KEY `IX_AiAssignmentCandidate_Run_Issue_Rank` (`RunId`,`IssueId`,`Rank`),
  CONSTRAINT `FK_AiAssignmentCandidate_Run` FOREIGN KEY (`RunId`) REFERENCES `aiassignmentrun` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mỗi (issue, user) một dòng có điểm - đây chính là format dữ liệu chuẩn cho learning-to-rank sau này';

-- Table: `aiassignmentdecision`
CREATE TABLE `aiassignmentdecision` (
  `Id` char(36) NOT NULL,
  `RunId` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL COMMENT 'XMOD -> Issue.Id',
  `SuggestedUserId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. Ứng viên Rank = 1',
  `SuggestedCandidateId` char(36) DEFAULT NULL,
  `FinalUserId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. Người thực sự được gán',
  `Outcome` varchar(20) NOT NULL DEFAULT 'Pending' COMMENT 'Pending / Accepted / Overridden / Rejected — NHÃN HUẤN LUYỆN',
  `OverrideReason` varchar(500) DEFAULT NULL COMMENT 'PM ghi lý do đổi người - dữ liệu quý nhất để cải thiện model',
  `DecidedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `DecidedAt` datetime(6) DEFAULT NULL,
  `ActualCycleTimeHours` decimal(9,2) DEFAULT NULL,
  `WasCompletedOnTime` tinyint(1) DEFAULT NULL,
  `WasReassignedLater` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Bị chuyển người sau đó = dấu hiệu gợi ý sai',
  `OutcomeEvaluatedAt` datetime(6) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiAssignmentDecision` (`RunId`,`IssueId`),
  KEY `IX_AiAssignmentDecision_Outcome` (`Outcome`,`CreatedAt`),
  KEY `IX_AiAssignmentDecision_Issue` (`IssueId`),
  KEY `FK_AiAssignmentDecision_Candidate` (`SuggestedCandidateId`),
  CONSTRAINT `FK_AiAssignmentDecision_Candidate` FOREIGN KEY (`SuggestedCandidateId`) REFERENCES `aiassignmentcandidate` (`Id`) ON DELETE SET NULL,
  CONSTRAINT `FK_AiAssignmentDecision_Run` FOREIGN KEY (`RunId`) REFERENCES `aiassignmentrun` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_AiAssignmentDecision_Outcome` CHECK ((`Outcome` in (_utf8mb4'Pending',_utf8mb4'Accepted',_utf8mb4'Overridden',_utf8mb4'Rejected')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Nhãn cho AI phân phối: PM có theo gợi ý không, và kết quả thực tế ra sao';

-- Table: `aiassignmentrun`
CREATE TABLE `aiassignmentrun` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `SprintId` char(36) DEFAULT NULL COMMENT 'XMOD -> Sprint.Id',
  `RequestedBy` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `TriggerSource` varchar(30) NOT NULL DEFAULT 'Manual' COMMENT 'Manual / AfterAiBreakdown / SprintPlanning - luồng "AI phân phối task VỪA ĐƯỢC AI bóc tách" dùng AfterAiBreakdown',
  `SourceGenerationLogId` char(36) DEFAULT NULL COMMENT 'XMOD -> AiGenerationLog.Id. Nối 2 AI với nhau',
  `Strategy` varchar(30) NOT NULL DEFAULT 'WeightedScore' COMMENT 'WeightedScore (giai đoạn 1) / LearnedRanker (giai đoạn 2) / RoundRobin (baseline đối chứng)',
  `ModelId` char(36) DEFAULT NULL COMMENT 'NULL nếu dùng scoring function thuần',
  `Weights` json DEFAULT NULL COMMENT 'Trọng số dùng cho lần chạy này, VD {"load":0.4,"skill":0.3,"history":0.2,"capacity":0.1} - lưu để tái lập',
  `CandidateUserIds` json DEFAULT NULL COMMENT 'Danh sách user được xét (thành viên project tại thời điểm chạy)',
  `IssueCount` int NOT NULL DEFAULT '0',
  `Status` varchar(20) NOT NULL DEFAULT 'Pending' COMMENT 'Pending / Processing / Completed / Failed',
  `ErrorMessage` varchar(1000) DEFAULT NULL,
  `LatencyMs` int DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `CompletedAt` datetime(6) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_AiAssignmentRun_Project` (`ProjectId`,`CreatedAt`),
  KEY `IX_AiAssignmentRun_Source` (`SourceGenerationLogId`),
  KEY `IX_AiAssignmentRun_Status_Created` (`Status`,`CreatedAt`),
  KEY `IX_AiAssignmentRun_Strategy_Created` (`Strategy`,`CreatedAt`),
  CONSTRAINT `CK_AiAssignmentRun_Status` CHECK ((`Status` in (_utf8mb4'Pending',_utf8mb4'Processing',_utf8mb4'Completed',_utf8mb4'Failed'))),
  CONSTRAINT `CK_AiAssignmentRun_Strategy` CHECK ((`Strategy` in (_utf8mb4'WeightedScore',_utf8mb4'LearnedRanker',_utf8mb4'RoundRobin',_utf8mb4'Hybrid')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Một lần chạy phân phối cho một tập issue';

-- Table: `aiconversationmemoryentry`
CREATE TABLE `aiconversationmemoryentry` (
  `Id` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ConversationSessionId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `SessionId` varchar(120) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `OrganizationId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `UserId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `AnchorKey` varchar(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `TurnIndex` int NOT NULL,
  `Category` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Title` varchar(220) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Keywords` varchar(500) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Summary` varchar(600) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ContentJson` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `CreatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AiConversationMemoryEntry_SessionAnchor` (`ConversationSessionId`,`AnchorKey`),
  KEY `IX_AiConversationMemoryEntry_TenantLock` (`OrganizationId`,`ProjectId`,`UserId`,`SessionId`),
  CONSTRAINT `FK_AiConvMemory_Session` FOREIGN KEY (`ConversationSessionId`) REFERENCES `aiconversationsession` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci COMMENT='Chỉ mục trí nhớ đánh mã trỏ (#mem-X) cho từng phiên Trợ Lý AI';

-- Table: `aiconversationsession`
CREATE TABLE `aiconversationsession` (
  `Id` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `SessionId` varchar(120) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `OrganizationId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `UserId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `CreatedByName` varchar(150) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Title` varchar(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Model` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `LastIntent` varchar(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `RecommendedTarget` varchar(30) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `TargetSprintId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci DEFAULT NULL,
  `TurnCount` int NOT NULL DEFAULT '0',
  `TaskCount` int NOT NULL DEFAULT '0',
  `TotalStoryPoints` decimal(8,2) NOT NULL DEFAULT '0.00',
  `MemoryCount` int NOT NULL DEFAULT '0',
  `ConversationHistoryJson` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProposalJson` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `IsDeleted` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `DeletedAtUtc` datetime(6) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiConversationSession_SessionId` (`SessionId`),
  KEY `IX_AiConversationSession_TenantUserProject` (`OrganizationId`,`ProjectId`,`UserId`,`IsDeleted`,`UpdatedAtUtc`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci COMMENT='Phiên làm việc hội thoại đa lượt của Trợ Lý AI, khóa cứng theo (OrganizationId, ProjectId, UserId)';

-- Table: `aidatacleaningrule`
CREATE TABLE `aidatacleaningrule` (
  `Id` char(36) NOT NULL,
  `Code` varchar(80) NOT NULL,
  `Name` varchar(200) NOT NULL,
  `RuleType` varchar(30) NOT NULL COMMENT 'SchemaValidation / PiiDetection / Deduplication / LengthCheck / LanguageCheck / Heuristic',
  `Severity` varchar(20) NOT NULL DEFAULT 'Warning' COMMENT 'Info / Warning / Error (Error = tự động Reject)',
  `Config` json DEFAULT NULL COMMENT 'Regex, ngưỡng min/max, danh sách từ cấm...',
  `AppliesTo` varchar(30) NOT NULL DEFAULT 'All' COMMENT 'Breakdown / Assignment / All',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiDataCleaningRule_Code` (`Code`),
  KEY `IX_AiDataCleaningRule_Name` (`Name`),
  CONSTRAINT `CK_AiDataCleaningRule_Severity` CHECK ((`Severity` in (_utf8mb4'Info',_utf8mb4'Warning',_utf8mb4'Error')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Rule làm sạch dạng cấu hình - không hard-code trong script Python';

-- Table: `aidataqualityflag`
CREATE TABLE `aidataqualityflag` (
  `Id` char(36) NOT NULL,
  `SampleId` char(36) NOT NULL,
  `RuleId` char(36) NOT NULL,
  `Severity` varchar(20) NOT NULL,
  `Message` varchar(1000) DEFAULT NULL,
  `FieldPath` varchar(200) DEFAULT NULL COMMENT 'VD: $.subTasks[0].acceptanceCriteria',
  `IsResolved` tinyint(1) NOT NULL DEFAULT '0',
  `ResolvedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `ResolvedAt` datetime(6) DEFAULT NULL,
  `DetectedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AiDataQualityFlag_Sample` (`SampleId`,`IsResolved`),
  KEY `IX_AiDataQualityFlag_Rule` (`RuleId`),
  KEY `IX_AiDataQualityFlag_Queue` (`IsResolved`,`Severity`,`DetectedAt`),
  CONSTRAINT `FK_AiDataQualityFlag_Rule` FOREIGN KEY (`RuleId`) REFERENCES `aidatacleaningrule` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_AiDataQualityFlag_Sample` FOREIGN KEY (`SampleId`) REFERENCES `aidatasetsample` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Kết quả chạy rule làm sạch trên từng mẫu';

-- Table: `aidataset`
CREATE TABLE `aidataset` (
  `Id` char(36) NOT NULL,
  `Code` varchar(80) NOT NULL COMMENT 'breakdown-vi-v1, assignment-ranking-v1',
  `Name` varchar(200) NOT NULL,
  `TaskType` varchar(30) NOT NULL COMMENT 'Breakdown / Assignment',
  `Description` text,
  `Languages` json DEFAULT NULL COMMENT '["vi","en"]',
  `CreatedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiDataset_Code` (`Code`),
  KEY `IX_AiDataset_Name` (`Name`),
  CONSTRAINT `CK_AiDataset_TaskType` CHECK ((`TaskType` in (_utf8mb4'Breakdown',_utf8mb4'Assignment')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Bộ dữ liệu huấn luyện';

-- Table: `aidatasetsample`
CREATE TABLE `aidatasetsample` (
  `Id` char(36) NOT NULL,
  `DatasetVersionId` char(36) NOT NULL,
  `SourceType` varchar(30) NOT NULL COMMENT 'AiSuggestedTask / AiAssignmentDecision / ManualCurated / Synthetic',
  `SourceRefId` char(36) DEFAULT NULL COMMENT 'XMOD: Id của bản ghi nguồn',
  `Instruction` mediumtext NOT NULL,
  `InputJson` json NOT NULL COMMENT 'Với Breakdown: {title, description, projectContext}. Với Assignment: {issue_features, candidates[]}',
  `OutputJson` json NOT NULL COMMENT 'Đầu ra CHUẨN đã qua người duyệt',
  `Language` varchar(10) NOT NULL DEFAULT 'vi',
  `TokenCount` int DEFAULT NULL COMMENT 'Loại bỏ mẫu vượt context window',
  `SplitType` varchar(20) NOT NULL DEFAULT 'Train' COMMENT 'Train / Validation / Test',
  `QualityStatus` varchar(20) NOT NULL DEFAULT 'Raw' COMMENT 'Raw -> Cleaned -> Approved / Rejected',
  `QualityScore` decimal(4,3) DEFAULT NULL COMMENT '0..1 do người duyệt chấm',
  `IsPiiRedacted` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'BẮT BUỘC = 1 trước khi Approved. Story thật hay chứa tên KH, email, tên hệ thống nội bộ',
  `ContentHash` char(64) NOT NULL COMMENT 'SHA-256 của Instruction+Input+Output - khử trùng lặp',
  `ReviewStatus` varchar(20) NOT NULL DEFAULT 'NotReviewed' COMMENT 'NotReviewed / Approved / Rejected / NeedsFix',
  `ReviewedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `ReviewedAt` datetime(6) DEFAULT NULL,
  `ReviewNote` varchar(1000) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiDatasetSample_Dedup` (`DatasetVersionId`,`ContentHash`) COMMENT 'Chặn mẫu trùng ngay ở tầng DB',
  KEY `IX_AiDatasetSample_Split` (`DatasetVersionId`,`SplitType`,`QualityStatus`),
  KEY `IX_AiDatasetSample_Source` (`SourceType`,`SourceRefId`),
  KEY `IX_AiDatasetSample_ReviewQueue` (`ReviewStatus`,`QualityStatus`,`CreatedAt`),
  KEY `IX_AiDatasetSample_Version_Review` (`DatasetVersionId`,`ReviewStatus`,`QualityStatus`,`CreatedAt`),
  KEY `IX_AiDatasetSample_TokenCount` (`DatasetVersionId`,`TokenCount`),
  FULLTEXT KEY `FT_AiDatasetSample_Instruction` (`Instruction`),
  CONSTRAINT `FK_AiDatasetSample_Version` FOREIGN KEY (`DatasetVersionId`) REFERENCES `aidatasetversion` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_AiDatasetSample_Quality` CHECK ((`QualityStatus` in (_utf8mb4'Raw',_utf8mb4'Cleaned',_utf8mb4'Approved',_utf8mb4'Rejected'))),
  CONSTRAINT `CK_AiDatasetSample_Split` CHECK ((`SplitType` in (_utf8mb4'Train',_utf8mb4'Validation',_utf8mb4'Test')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Từng mẫu huấn luyện. Export ra JSONL từ bảng này';

-- Table: `aidatasetversion`
CREATE TABLE `aidatasetversion` (
  `Id` char(36) NOT NULL,
  `DatasetId` char(36) NOT NULL,
  `VersionTag` varchar(40) NOT NULL COMMENT 'v1.0.0',
  `SampleCount` int NOT NULL DEFAULT '0',
  `TrainCount` int NOT NULL DEFAULT '0',
  `ValidationCount` int NOT NULL DEFAULT '0',
  `TestCount` int NOT NULL DEFAULT '0',
  `SplitSeed` int DEFAULT NULL COMMENT 'Seed chia split - BẮT BUỘC để tái lập được kết quả',
  `Checksum` char(64) DEFAULT NULL COMMENT 'SHA-256 của file JSONL export',
  `ExportPath` varchar(500) DEFAULT NULL,
  `IsFrozen` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Đã đóng băng thì KHÔNG được sửa sample nữa',
  `FrozenAt` datetime(6) DEFAULT NULL,
  `Notes` text,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiDatasetVersion` (`DatasetId`,`VersionTag`),
  CONSTRAINT `FK_AiDatasetVersion_Dataset` FOREIGN KEY (`DatasetId`) REFERENCES `aidataset` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Version hóa dataset - so sánh model chỉ có ý nghĩa khi cùng dataset version';

-- Table: `aievaluationresult`
CREATE TABLE `aievaluationresult` (
  `Id` char(36) NOT NULL,
  `TrainingRunId` char(36) DEFAULT NULL COMMENT 'NULL nếu đánh giá model gốc / prompt thuần (baseline)',
  `ModelId` char(36) DEFAULT NULL,
  `DatasetVersionId` char(36) NOT NULL,
  `SplitType` varchar(20) NOT NULL DEFAULT 'Test',
  `MetricName` varchar(80) NOT NULL COMMENT 'Breakdown: json_valid_rate, schema_match_rate, avg_edit_distance, keep_rate, rouge_l. Assignment: precision@1, ndcg@3, mae_workload_gap',
  `MetricValue` decimal(12,6) NOT NULL,
  `SampleSize` int DEFAULT NULL,
  `Notes` varchar(500) DEFAULT NULL,
  `EvaluatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AiEvaluationResult_Run` (`TrainingRunId`,`MetricName`),
  KEY `IX_AiEvaluationResult_Model` (`ModelId`,`MetricName`),
  KEY `IX_AiEvaluationResult_Dataset_Metric` (`DatasetVersionId`,`SplitType`,`MetricName`),
  CONSTRAINT `FK_AiEvaluationResult_Dataset` FOREIGN KEY (`DatasetVersionId`) REFERENCES `aidatasetversion` (`Id`),
  CONSTRAINT `FK_AiEvaluationResult_Model` FOREIGN KEY (`ModelId`) REFERENCES `aimodel` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_AiEvaluationResult_TrainingRun` FOREIGN KEY (`TrainingRunId`) REFERENCES `aitrainingrun` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Không có bảng này thì không biết fine-tune có tốt hơn prompt thuần hay không';

-- Table: `aigenerationlog`
CREATE TABLE `aigenerationlog` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL COMMENT 'XMOD -> Issue.Id (Story gốc được yêu cầu chia nhỏ)',
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id. Denormalize để rate-limit theo project không phải JOIN',
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id (PO/Tech Lead kích hoạt)',
  `ModelId` char(36) DEFAULT NULL,
  `PromptTemplateId` char(36) DEFAULT NULL,
  `InputText` text COMMENT 'Mô tả bổ sung người dùng nhập',
  `RenderedPrompt` mediumtext COMMENT 'Prompt cuối cùng đã ghép - BẮT BUỘC lưu để tái lập kết quả',
  `RawResponseJson` mediumtext COMMENT 'Phản hồi thô trước khi parse, phục vụ audit & đổi logic parse',
  `ParsedJson` json DEFAULT NULL COMMENT 'Sau khi parse & validate schema',
  `Status` varchar(20) NOT NULL DEFAULT 'Pending' COMMENT 'Pending / Processing / Completed / Failed / Cancelled',
  `ErrorMessage` varchar(1000) DEFAULT NULL,
  `ErrorCode` varchar(50) DEFAULT NULL COMMENT 'Timeout / InvalidJson / SchemaMismatch / OllamaUnavailable',
  `PromptTokens` int DEFAULT NULL,
  `CompletionTokens` int DEFAULT NULL,
  `LatencyMs` int DEFAULT NULL COMMENT 'Theo dõi hiệu năng model cục bộ',
  `RetryCount` int NOT NULL DEFAULT '0',
  `HangfireJobId` varchar(64) DEFAULT NULL COMMENT 'Truy vết ngược sang Hangfire dashboard khi debug',
  `AppliedAt` datetime(6) DEFAULT NULL COMMENT 'Thời điểm user bấm "Áp dụng". NULL = chưa từng áp dụng',
  `AppliedCount` int NOT NULL DEFAULT '0' COMMENT 'Số sub-task thực sự được tạo (có thể < số gợi ý)',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `CompletedAt` datetime(6) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_AiGenerationLog_Issue` (`IssueId`,`CreatedAt`),
  KEY `IX_AiGenerationLog_RateLimit` (`ProjectId`,`CreatedAt`) COMMENT 'Đếm số request gần đây để rate-limit',
  KEY `IX_AiGenerationLog_Status` (`Status`,`CreatedAt`),
  KEY `IX_AiGenerationLog_User` (`UserId`,`CreatedAt`),
  KEY `FK_AiGenerationLog_Model` (`ModelId`),
  KEY `FK_AiGenerationLog_Prompt` (`PromptTemplateId`),
  KEY `IX_AiGenerationLog_HangfireJobId` (`HangfireJobId`),
  KEY `IX_AiGenerationLog_Error` (`ErrorCode`,`CreatedAt`),
  CONSTRAINT `FK_AiGenerationLog_Model` FOREIGN KEY (`ModelId`) REFERENCES `aimodel` (`Id`),
  CONSTRAINT `FK_AiGenerationLog_Prompt` FOREIGN KEY (`PromptTemplateId`) REFERENCES `aiprompttemplate` (`Id`),
  CONSTRAINT `CK_AiGenerationLog_Status` CHECK ((`Status` in (_utf8mb4'Pending',_utf8mb4'Processing',_utf8mb4'Completed',_utf8mb4'Failed',_utf8mb4'Cancelled')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mỗi lần yêu cầu AI chia nhỏ Story';

-- Table: `aimodel`
CREATE TABLE `aimodel` (
  `Id` char(36) NOT NULL,
  `Code` varchar(100) NOT NULL COMMENT 'qwen2.5:3b-instruct, qwen2.5:3b-scrum-lora-v1',
  `DisplayName` varchar(150) NOT NULL,
  `Provider` varchar(50) NOT NULL DEFAULT 'Ollama' COMMENT 'Ollama / OpenAI / Local',
  `TaskType` varchar(30) NOT NULL COMMENT 'Breakdown / Assignment / Embedding',
  `BaseModelCode` varchar(100) DEFAULT NULL COMMENT 'Model gốc nếu đây là bản fine-tune',
  `AdapterPath` varchar(500) DEFAULT NULL COMMENT 'Đường dẫn LoRA adapter / Modelfile',
  `TrainingRunId` char(36) DEFAULT NULL COMMENT 'XMOD -> AiTrainingRun.Id nếu sinh từ fine-tune',
  `IsActive` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Model đang được dùng ở production',
  `ContextWindow` int DEFAULT NULL,
  `DefaultParams` json DEFAULT NULL COMMENT 'temperature, top_p, num_predict, seed...',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiModel_Code` (`Code`),
  KEY `IX_AiModel_Task_Active` (`TaskType`,`IsActive`),
  KEY `IX_AiModel_DisplayName` (`DisplayName`),
  CONSTRAINT `CK_AiModel_TaskType` CHECK ((`TaskType` in (_utf8mb4'Breakdown',_utf8mb4'Assignment',_utf8mb4'Embedding')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Registry model - BẮT BUỘC có nếu định fine-tune: phải biết kết quả nào sinh bởi model nào để so sánh A/B';

-- Table: `aiprompttemplate`
CREATE TABLE `aiprompttemplate` (
  `Id` char(36) NOT NULL,
  `Code` varchar(80) NOT NULL COMMENT 'breakdown.system.v1',
  `Version` int NOT NULL DEFAULT '1',
  `TaskType` varchar(30) NOT NULL,
  `Language` varchar(10) NOT NULL DEFAULT 'vi' COMMENT 'vi / en / auto',
  `SystemPrompt` mediumtext NOT NULL,
  `UserTemplate` mediumtext COMMENT 'Template có placeholder {{Title}}, {{Description}}, {{IssueTypes}}',
  `JsonSchema` json DEFAULT NULL COMMENT 'QUAN TRỌNG: schema gửi vào tham số `format` của Ollama để ÉP định dạng ở mức decoder. Giải quyết bài toán "AI sinh task thừa/sai format" mà KHÔNG cần fine-tune',
  `IsActive` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiPromptTemplate` (`Code`,`Version`),
  KEY `IX_AiPromptTemplate_Active` (`TaskType`,`IsActive`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Prompt có version - không hard-code prompt trong C#, nếu không sẽ không A/B test được';

-- Table: `aisuggestedtask`
CREATE TABLE `aisuggestedtask` (
  `Id` char(36) NOT NULL,
  `AiGenerationLogId` char(36) NOT NULL,
  `OrderIndex` int NOT NULL DEFAULT '0',
  `OriginalSummary` varchar(500) NOT NULL,
  `OriginalDescription` text,
  `OriginalAcceptanceCriteria` json DEFAULT NULL COMMENT 'Mảng chuỗi AC do AI sinh',
  `OriginalEstimatePoints` decimal(6,2) DEFAULT NULL,
  `OriginalSuggestedSkills` json DEFAULT NULL COMMENT 'AI gợi ý skill cần có -> nạp vào IssueRequiredSkill',
  `FinalSummary` varchar(500) DEFAULT NULL,
  `FinalDescription` text,
  `FinalAcceptanceCriteria` json DEFAULT NULL,
  `FinalEstimatePoints` decimal(6,2) DEFAULT NULL,
  `UserAction` varchar(20) NOT NULL DEFAULT 'Pending' COMMENT 'Pending / Kept / Edited / Rejected — ĐÂY LÀ NHÃN HUẤN LUYỆN QUAN TRỌNG NHẤT',
  `EditDistanceRatio` decimal(5,4) DEFAULT NULL COMMENT '0.0 = giữ nguyên, 1.0 = viết lại hoàn toàn. Tính bằng Levenshtein chuẩn hóa',
  `RejectReason` varchar(500) DEFAULT NULL COMMENT 'Vì sao bỏ gợi ý này - dữ liệu vàng để cải thiện prompt',
  `CreatedIssueId` char(36) DEFAULT NULL COMMENT 'XMOD -> Issue.Id nếu đã được tạo thành Sub-task thật',
  `ReviewedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `ReviewedAt` datetime(6) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AiSuggestedTask_Log` (`AiGenerationLogId`,`OrderIndex`),
  KEY `IX_AiSuggestedTask_Action` (`UserAction`,`CreatedAt`) COMMENT 'Truy vấn export dataset theo nhãn + thời gian',
  KEY `IX_AiSuggestedTask_CreatedIssue` (`CreatedIssueId`),
  FULLTEXT KEY `FT_AiSuggestedTask_Search` (`OriginalSummary`,`OriginalDescription`,`FinalSummary`,`FinalDescription`),
  CONSTRAINT `FK_AiSuggestedTask_Log` FOREIGN KEY (`AiGenerationLogId`) REFERENCES `aigenerationlog` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_AiSuggestedTask_Action` CHECK ((`UserAction` in (_utf8mb4'Pending',_utf8mb4'Kept',_utf8mb4'Edited',_utf8mb4'Rejected')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BẢNG CỐT LÕI CHO FINE-TUNE. Chỉ lưu RawResponseJson như thiết kế v2.0 thì KHÔNG BAO GIỜ biết người dùng đã sửa gì -> mất sạch tín hiệu huấn luyện';

-- Table: `aitrainingrun`
CREATE TABLE `aitrainingrun` (
  `Id` char(36) NOT NULL,
  `DatasetVersionId` char(36) NOT NULL,
  `Name` varchar(200) NOT NULL,
  `TaskType` varchar(30) NOT NULL,
  `BaseModelCode` varchar(100) NOT NULL COMMENT 'qwen2.5:3b-instruct',
  `Method` varchar(30) NOT NULL DEFAULT 'LoRA' COMMENT 'LoRA / QLoRA / FullFineTune / GBDT (cho assignment)',
  `Hyperparameters` json DEFAULT NULL COMMENT 'lora_r, lora_alpha, lr, epochs, batch_size, seed',
  `Status` varchar(20) NOT NULL DEFAULT 'Queued' COMMENT 'Queued / Running / Completed / Failed / Cancelled',
  `ArtifactPath` varchar(500) DEFAULT NULL COMMENT 'Đường dẫn adapter / .gguf sau khi convert',
  `LogPath` varchar(500) DEFAULT NULL,
  `TrainLoss` decimal(10,6) DEFAULT NULL,
  `ValidationLoss` decimal(10,6) DEFAULT NULL,
  `DurationSeconds` int DEFAULT NULL,
  `HardwareInfo` varchar(255) DEFAULT NULL COMMENT 'GPU/CPU dùng để train, để so sánh công bằng',
  `ErrorMessage` text,
  `StartedAt` datetime(6) DEFAULT NULL,
  `FinishedAt` datetime(6) DEFAULT NULL,
  `CreatedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_AiTrainingRun_Dataset` (`DatasetVersionId`),
  KEY `IX_AiTrainingRun_Name` (`Name`),
  KEY `IX_AiTrainingRun_Status_Created` (`Status`,`CreatedAt`),
  KEY `IX_AiTrainingRun_Task_Status` (`TaskType`,`Status`,`CreatedAt`),
  CONSTRAINT `FK_AiTrainingRun_Dataset` FOREIGN KEY (`DatasetVersionId`) REFERENCES `aidatasetversion` (`Id`),
  CONSTRAINT `CK_AiTrainingRun_Status` CHECK ((`Status` in (_utf8mb4'Queued',_utf8mb4'Running',_utf8mb4'Completed',_utf8mb4'Failed',_utf8mb4'Cancelled')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mỗi lần fine-tune - lưu đủ để tái lập thí nghiệm';

-- Table: `attachment`
CREATE TABLE `attachment` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `UploadedBy` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `FileName` varchar(255) NOT NULL COMMENT 'Tên file gốc',
  `StoredPath` varchar(500) NOT NULL COMMENT 'Đường dẫn local / S3 key',
  `ContentType` varchar(120) NOT NULL COMMENT 'BỔ SUNG: cần cho Content-Disposition khi tải về',
  `FileSizeBytes` bigint NOT NULL COMMENT 'BỔ SUNG: kiểm tra quota',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_Attachment_Issue` (`IssueId`),
  KEY `IX_Attachment_FileName` (`FileName`),
  KEY `IX_Attachment_CreatedAt` (`CreatedAt`),
  CONSTRAINT `FK_Attachment_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='File đính kèm';

-- Table: `board`
CREATE TABLE `board` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `Name` varchar(150) NOT NULL,
  `Type` varchar(20) NOT NULL COMMENT 'Scrum (gắn Sprint) hoặc Kanban (liên tục)',
  `IsDefault` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Board_Name` (`ProjectId`,`Name`),
  KEY `IX_Board_Name` (`Name`),
  CONSTRAINT `FK_Board_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_Board_Type` CHECK ((`Type` in (_utf8mb4'Scrum',_utf8mb4'Kanban')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Một project có thể có nhiều board';

-- Table: `boardcolumn`
CREATE TABLE `boardcolumn` (
  `Id` char(36) NOT NULL,
  `BoardId` char(36) NOT NULL,
  `StatusId` char(36) NOT NULL COMMENT 'Cột ánh xạ tới WorkflowStatus nào',
  `Name` varchar(80) DEFAULT NULL COMMENT 'Ghi đè tên hiển thị, NULL = lấy theo status',
  `OrderIndex` int NOT NULL DEFAULT '0',
  `WipLimit` int DEFAULT NULL COMMENT 'BỔ SUNG: Mục 5.5 yêu cầu WIP limit nhưng v2.0 không có chỗ lưu',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_BoardColumn_Status` (`BoardId`,`StatusId`),
  KEY `FK_BoardColumn_Status` (`StatusId`),
  KEY `IX_BoardColumn_Name` (`Name`),
  KEY `IX_BoardColumn_Order` (`BoardId`,`OrderIndex`),
  CONSTRAINT `FK_BoardColumn_Board` FOREIGN KEY (`BoardId`) REFERENCES `board` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_BoardColumn_Status` FOREIGN KEY (`StatusId`) REFERENCES `workflowstatus` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_BoardColumn_Wip` CHECK (((`WipLimit` is null) or (`WipLimit` > 0)))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG: cột board + giới hạn WIP';

-- Table: `comment`
CREATE TABLE `comment` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `ParentCommentId` char(36) DEFAULT NULL COMMENT 'BỔ SUNG: reply lồng nhau',
  `Content` mediumtext NOT NULL COMMENT 'Markdown',
  `MentionedUserIds` json DEFAULT NULL COMMENT 'BỔ SUNG: mảng GUID được @mention, để module Notification xử lý',
  `IsEdited` tinyint(1) NOT NULL DEFAULT '0',
  `IsDeleted` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_Comment_Issue` (`IssueId`,`CreatedAt`),
  KEY `IX_Comment_Parent` (`ParentCommentId`),
  KEY `IX_Comment_User_Created` (`UserId`,`CreatedAt`),
  FULLTEXT KEY `FT_Comment_Content` (`Content`),
  CONSTRAINT `FK_Comment_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_Comment_Parent` FOREIGN KEY (`ParentCommentId`) REFERENCES `comment` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Bình luận do người dùng chủ động viết';

-- Table: `externallogin`
CREATE TABLE `externallogin` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `Provider` varchar(50) NOT NULL COMMENT 'Google / Microsoft / Facebook',
  `ProviderKey` varchar(255) NOT NULL COMMENT 'claim "sub" - KHÔNG dùng email vì email đổi được',
  `LinkedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_ExternalLogin_Provider` (`Provider`,`ProviderKey`),
  KEY `IX_ExternalLogin_UserId` (`UserId`),
  CONSTRAINT `FK_ExternalLogin_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Liên kết đăng nhập OAuth2';

-- Table: `issue`
CREATE TABLE `issue` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `IssueNumber` int NOT NULL COMMENT 'BỔ SUNG: số thứ tự trong project, ghép Project.ProjectKey thành "PROJ-123"',
  `SprintId` char(36) DEFAULT NULL COMMENT 'XMOD -> Sprint.Id. NULL = còn ở Backlog',
  `ParentId` char(36) DEFAULT NULL COMMENT 'Self-ref: Epic -> Story -> Sub-task',
  `EpicId` char(36) DEFAULT NULL COMMENT 'BỔ SUNG: denormalize Epic gốc, tránh đệ quy khi gom nhóm Backlog',
  `AssigneeId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `ReporterId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `StatusId` char(36) NOT NULL COMMENT 'XMOD -> WorkflowStatus.Id',
  `IssueTypeId` char(36) NOT NULL COMMENT 'XMOD -> IssueType.Id',
  `PriorityId` char(36) DEFAULT NULL COMMENT 'XMOD -> Priority.Id',
  `Title` varchar(500) NOT NULL,
  `Description` mediumtext,
  `StoryPoints` decimal(6,2) DEFAULT NULL COMMENT 'DECIMAL thay INT để hỗ trợ 0.5 point',
  `OriginalEstimateMinutes` int DEFAULT NULL,
  `TimeSpentMinutes` int NOT NULL DEFAULT '0' COMMENT 'AI ASSIGNMENT: feature ước lượng độ chính xác',
  `RankOrder` decimal(30,15) NOT NULL COMMENT 'Chèn giữa = trung bình cộng 2 rank kề. Job rebalance khi khoảng cách < 1e-9',
  `DueDate` date DEFAULT NULL,
  `StartedAt` datetime(6) DEFAULT NULL COMMENT 'AI ASSIGNMENT: lần đầu vào trạng thái InProgress',
  `ResolvedAt` datetime(6) DEFAULT NULL COMMENT 'AI ASSIGNMENT: thời điểm vào Done, dùng tính cycle time',
  `IsAiGenerated` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Sub-task do AI Breakdown sinh ra',
  `AiGenerationLogId` char(36) DEFAULT NULL COMMENT 'XMOD -> AiGenerationLog.Id. Truy vết sub-task đến từ request AI nào',
  `IsAiAssigned` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'BỔ SUNG: assignee hiện tại do AI gợi ý và được chấp nhận',
  `IsDeleted` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  `IsBlocked` tinyint(1) NOT NULL DEFAULT '0',
  `BlockReason` varchar(500) DEFAULT NULL,
  `BlockedAt` datetime(6) DEFAULT NULL,
  `EstimatedHours` decimal(5,2) DEFAULT NULL,
  `RemainingHours` decimal(5,2) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Issue_Key` (`ProjectId`,`IssueNumber`),
  KEY `IX_Issue_Backlog` (`ProjectId`,`SprintId`,`RankOrder`) COMMENT 'Truy vấn Backlog & Board',
  KEY `IX_Issue_Sprint_Status` (`SprintId`,`StatusId`),
  KEY `IX_Issue_Assignee` (`AssigneeId`,`StatusId`) COMMENT 'AI ASSIGNMENT: tính workload hiện tại',
  KEY `IX_Issue_Parent` (`ParentId`),
  KEY `IX_Issue_Epic` (`EpicId`),
  KEY `IX_Issue_AiLog` (`AiGenerationLogId`),
  KEY `IX_Issue_Resolved` (`ProjectId`,`ResolvedAt`) COMMENT 'Báo cáo velocity & cycle time',
  KEY `IX_Issue_Project_Recent` (`ProjectId`,`IsDeleted`,`CreatedAt`),
  KEY `IX_Issue_Board_Filter` (`SprintId`,`StatusId`,`IsDeleted`,`RankOrder`),
  KEY `IX_Issue_Assignee_Workload` (`AssigneeId`,`IsDeleted`,`StatusId`,`DueDate`),
  KEY `IX_Issue_Project_Due` (`ProjectId`,`IsDeleted`,`DueDate`),
  KEY `IX_Issue_Reporter_Created` (`ReporterId`,`CreatedAt`),
  FULLTEXT KEY `FT_Issue_Search` (`Title`,`Description`),
  CONSTRAINT `FK_Issue_Parent` FOREIGN KEY (`ParentId`) REFERENCES `issue` (`Id`) ON DELETE SET NULL,
  CONSTRAINT `CK_Issue_AiLogConsistency` CHECK (((`IsAiGenerated` = 0) or (`AiGenerationLogId` is not null))),
  CONSTRAINT `CK_Issue_Points` CHECK (((`StoryPoints` is null) or (`StoryPoints` >= 0)))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Entity trung tâm: Epic/Story/Task/Bug/Sub-task';

-- Table: `issueassignmenthistory`
CREATE TABLE `issueassignmenthistory` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `FromAssigneeId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. NULL = chưa gán ai',
  `ToAssigneeId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. NULL = gỡ assignee',
  `AssignedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. NULL nếu do AI tự gán',
  `AssignmentSource` varchar(20) NOT NULL DEFAULT 'Manual' COMMENT 'Manual / AiSuggested / AiAuto / SelfPick',
  `AiCandidateId` char(36) DEFAULT NULL COMMENT 'XMOD -> AiAssignmentCandidate.Id nếu đến từ gợi ý AI',
  `StoryPointsAtTime` decimal(6,2) DEFAULT NULL COMMENT 'Snapshot point tại thời điểm gán (point có thể bị đổi sau)',
  `Reason` varchar(500) DEFAULT NULL COMMENT 'Lý do override nếu PM không theo gợi ý AI',
  `AssignedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_IssueAssignHistory_Issue` (`IssueId`,`AssignedAt`),
  KEY `IX_IssueAssignHistory_To` (`ToAssigneeId`,`AssignedAt`),
  KEY `IX_IssueAssignHistory_Source` (`AssignmentSource`,`AssignedAt`),
  KEY `IX_IssueAssignHistory_AssignedAt` (`AssignedAt`),
  CONSTRAINT `FK_IssueAssignHistory_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_IssueAssignHistory_Source` CHECK ((`AssignmentSource` in (_utf8mb4'Manual',_utf8mb4'AiSuggested',_utf8mb4'AiAuto',_utf8mb4'SelfPick')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG - BẢNG QUAN TRỌNG NHẤT cho AI phân phối task: toàn bộ lịch sử giao việc + nguồn gán';

-- Table: `issuecomponentlink`
CREATE TABLE `issuecomponentlink` (
  `IssueId` char(36) NOT NULL,
  `ComponentId` char(36) NOT NULL COMMENT 'XMOD -> ProjectComponent.Id',
  PRIMARY KEY (`IssueId`,`ComponentId`),
  KEY `IX_IssueComponent_Component` (`ComponentId`),
  CONSTRAINT `FK_IssueComponent_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG: v2.0 yêu cầu báo cáo theo Component nhưng thiếu bảng nối này';

-- Table: `issuelabel`
CREATE TABLE `issuelabel` (
  `IssueId` char(36) NOT NULL,
  `LabelId` char(36) NOT NULL,
  PRIMARY KEY (`IssueId`,`LabelId`),
  KEY `IX_IssueLabel_Label` (`LabelId`),
  CONSTRAINT `FK_IssueLabel_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_IssueLabel_Label` FOREIGN KEY (`LabelId`) REFERENCES `label` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='N-N Issue <-> Label';

-- Table: `issuelink`
CREATE TABLE `issuelink` (
  `Id` char(36) NOT NULL,
  `SourceIssueId` char(36) NOT NULL,
  `TargetIssueId` char(36) NOT NULL,
  `LinkType` varchar(30) NOT NULL COMMENT 'Blocks / IsBlockedBy / Relates / Duplicates / IsDuplicatedBy',
  `CreatedBy` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_IssueLink` (`SourceIssueId`,`TargetIssueId`,`LinkType`),
  KEY `IX_IssueLink_Target` (`TargetIssueId`),
  CONSTRAINT `FK_IssueLink_Source` FOREIGN KEY (`SourceIssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_IssueLink_Target` FOREIGN KEY (`TargetIssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_IssueLink_NotSelf` CHECK ((`SourceIssueId` <> `TargetIssueId`)),
  CONSTRAINT `CK_IssueLink_Type` CHECK ((`LinkType` in (_utf8mb4'Blocks',_utf8mb4'IsBlockedBy',_utf8mb4'Relates',_utf8mb4'Duplicates',_utf8mb4'IsDuplicatedBy')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Quan hệ ngang giữa issue. Tạo Blocks thì tự sinh bản ghi IsBlockedBy ngược chiều';

-- Table: `issueprioritycriteria`
CREATE TABLE `issueprioritycriteria` (
  `IssueId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BusinessValue` decimal(6,2) NOT NULL DEFAULT '5.00',
  `TimeCriticality` decimal(6,2) NOT NULL DEFAULT '5.00',
  `RiskReduction` decimal(6,2) NOT NULL DEFAULT '3.00',
  `LastTopsisScore` decimal(8,6) DEFAULT NULL,
  `UpdatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`IssueId`),
  KEY `IX_IssuePriorityCriteria_Project` (`ProjectId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `issuerequiredskill`
CREATE TABLE `issuerequiredskill` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `SkillId` char(36) NOT NULL COMMENT 'XMOD -> SkillCatalog.Id',
  `MinLevel` tinyint NOT NULL DEFAULT '1' COMMENT '1..5',
  `Weight` decimal(4,3) NOT NULL DEFAULT '1.000' COMMENT 'Trọng số khi tính skill-match score',
  `Source` varchar(20) NOT NULL DEFAULT 'Manual' COMMENT 'Manual / AI / DerivedFromComponent',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_IssueRequiredSkill` (`IssueId`,`SkillId`),
  KEY `IX_IssueRequiredSkill_Skill` (`SkillId`),
  CONSTRAINT `FK_IssueRequiredSkill_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_IssueRequiredSkill_Level` CHECK ((`MinLevel` between 1 and 5)),
  CONSTRAINT `CK_IssueRequiredSkill_Source` CHECK ((`Source` in (_utf8mb4'Manual',_utf8mb4'AI',_utf8mb4'DerivedFromComponent')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG - AI ASSIGNMENT: kỹ năng yêu cầu của task, ghép với UserSkill để tính skill-match';

-- Table: `issuestatushistory`
CREATE TABLE `issuestatushistory` (
  `Id` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `FromStatusId` char(36) DEFAULT NULL COMMENT 'XMOD. NULL = trạng thái đầu tiên khi tạo',
  `ToStatusId` char(36) NOT NULL COMMENT 'XMOD -> WorkflowStatus.Id',
  `FromCategory` varchar(20) DEFAULT NULL,
  `ToCategory` varchar(20) NOT NULL,
  `ChangedBy` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id',
  `DurationSeconds` bigint DEFAULT NULL COMMENT 'Thời gian ĐÃ Ở trạng thái trước đó - tính sẵn khi ghi',
  `ChangedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_IssueStatusHistory_Issue` (`IssueId`,`ChangedAt`),
  KEY `IX_IssueStatusHistory_Category_Date` (`ToCategory`,`ChangedAt`),
  KEY `IX_IssueStatusHistory_ChangedAt` (`ChangedAt`),
  CONSTRAINT `FK_IssueStatusHistory_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG - AI ASSIGNMENT: ActivityLog dạng text không tính được cycle time. Bảng này lưu có cấu trúc + duration tính sẵn';

-- Table: `issuetype`
CREATE TABLE `issuetype` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `Name` varchar(60) NOT NULL COMMENT 'Epic / Story / Task / Bug / Sub-task',
  `IconKey` varchar(50) DEFAULT NULL,
  `ColorHex` char(7) NOT NULL DEFAULT '#0052CC',
  `IsSubtask` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Validate khi gán ParentId',
  `HierarchyLevel` tinyint NOT NULL DEFAULT '1' COMMENT '2=Epic, 1=Story/Task/Bug, 0=Sub-task',
  `OrderIndex` int NOT NULL DEFAULT '0',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_IssueType_Name` (`ProjectId`,`Name`),
  KEY `IX_IssueType_Name` (`Name`),
  KEY `IX_IssueType_Project_Order` (`ProjectId`,`OrderIndex`),
  CONSTRAINT `FK_IssueType_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Loại issue cấu hình theo từng project';

-- Table: `issueversionlink`
CREATE TABLE `issueversionlink` (
  `IssueId` char(36) NOT NULL,
  `VersionId` char(36) NOT NULL COMMENT 'XMOD -> ProjectVersion.Id',
  `LinkType` varchar(20) NOT NULL DEFAULT 'FixVersion' COMMENT 'FixVersion / AffectsVersion',
  PRIMARY KEY (`IssueId`,`VersionId`,`LinkType`),
  KEY `IX_IssueVersion_Version` (`VersionId`),
  CONSTRAINT `FK_IssueVersion_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_IssueVersion_LinkType` CHECK ((`LinkType` in (_utf8mb4'FixVersion',_utf8mb4'AffectsVersion')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG: bảng nối Issue <-> Version cho release note';

-- Table: `issuewatcher`
CREATE TABLE `issuewatcher` (
  `IssueId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`IssueId`,`UserId`),
  KEY `IX_IssueWatcher_UserId` (`UserId`),
  CONSTRAINT `FK_IssueWatcher_Issue` FOREIGN KEY (`IssueId`) REFERENCES `issue` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='N-N theo dõi issue';

-- Table: `label`
CREATE TABLE `label` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `Name` varchar(60) NOT NULL,
  `ColorHex` char(7) NOT NULL DEFAULT '#DFE1E6',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Label_Name` (`ProjectId`,`Name`),
  KEY `IX_Label_Name` (`Name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Nhãn tự do theo project';

-- Table: `notification`
CREATE TABLE `notification` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id (người nhận)',
  `Type` varchar(50) NOT NULL COMMENT 'IssueAssigned / NewComment / Mention / SprintEnding / AiBreakdownCompleted / AiBreakdownFailed / AiAssignmentReady',
  `Title` varchar(255) NOT NULL,
  `Content` text,
  `EntityType` varchar(50) DEFAULT NULL COMMENT 'BỔ SUNG: Issue / Sprint / Project / AiGenerationLog',
  `EntityId` char(36) DEFAULT NULL COMMENT 'BỔ SUNG: v2.0 thiếu cột này -> bấm vào thông báo không biết đi đâu',
  `ProjectId` char(36) DEFAULT NULL COMMENT 'XMOD: lọc thông báo theo project',
  `ActorId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. NULL = do hệ thống/AI',
  `IsRead` tinyint(1) NOT NULL DEFAULT '0',
  `ReadAt` datetime(6) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_Notification_Inbox` (`UserId`,`IsRead`,`CreatedAt`) COMMENT 'Truy vấn Notification Center + badge đếm',
  KEY `IX_Notification_Entity` (`EntityType`,`EntityId`),
  KEY `IX_Notification_Project_Created` (`ProjectId`,`CreatedAt`),
  KEY `IX_Notification_Type_Created` (`Type`,`CreatedAt`),
  FULLTEXT KEY `FT_Notification_Search` (`Title`,`Content`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Thông báo, kết hợp SignalR đẩy realtime';

-- Table: `organization`
CREATE TABLE `organization` (
  `Id` char(36) NOT NULL,
  `Name` varchar(200) NOT NULL,
  `Slug` varchar(80) NOT NULL COMMENT 'URL-friendly, dùng cho subdomain/route',
  `OwnerId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Organization_Slug` (`Slug`),
  KEY `IX_Organization_OwnerId` (`OwnerId`),
  KEY `IX_Organization_Name` (`Name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Workspace cấp cao nhất, tương đương Site trong Jira Cloud';

-- Table: `organizationinvitation`
CREATE TABLE `organizationinvitation` (
  `Id` char(36) NOT NULL,
  `OrgId` char(36) NOT NULL,
  `Email` varchar(256) NOT NULL,
  `Role` varchar(20) NOT NULL DEFAULT 'Member',
  `InvitedByUserId` char(36) NOT NULL,
  `Status` varchar(20) NOT NULL DEFAULT 'Pending',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `RespondedAt` datetime(6) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_OrganizationInvitation_Org` (`OrgId`,`Status`),
  KEY `IX_OrganizationInvitation_Email` (`Email`,`Status`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `organizationinvitelink`
CREATE TABLE `organizationinvitelink` (
  `Token` varchar(64) NOT NULL,
  `OrgId` char(36) NOT NULL,
  `Role` varchar(20) NOT NULL DEFAULT 'Member',
  `CreatedByUserId` char(36) NOT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  PRIMARY KEY (`Token`),
  KEY `IX_OrganizationInviteLink_Org` (`OrgId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `organizationmember`
CREATE TABLE `organizationmember` (
  `Id` char(36) NOT NULL,
  `OrgId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `Role` varchar(20) NOT NULL DEFAULT 'Member',
  `JoinedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_OrganizationMember` (`OrgId`,`UserId`),
  KEY `IX_OrganizationMember_Org` (`OrgId`),
  KEY `IX_OrganizationMember_User` (`UserId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `organizationworkflowtemplate`
CREATE TABLE `organizationworkflowtemplate` (
  `Id` varchar(64) NOT NULL,
  `OrgId` char(36) DEFAULT NULL,
  `Name` varchar(100) NOT NULL,
  `ManagementType` varchar(20) NOT NULL DEFAULT 'Scrum',
  `StatusesJson` text NOT NULL,
  `IsDefault` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  `IsPreset` tinyint(1) NOT NULL DEFAULT '0',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  `Code` varchar(50) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_OrganizationWorkflowTemplate_Org` (`OrgId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `otpcode`
CREATE TABLE `otpcode` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `CodeHash` varchar(255) NOT NULL COMMENT 'HASH của OTP, không lưu plain-text',
  `Purpose` varchar(30) NOT NULL COMMENT 'VerifyEmail / ResetPassword / Login2FA',
  `ExpiresAt` datetime(6) NOT NULL,
  `IsUsed` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Chống replay',
  `AttemptCount` int NOT NULL DEFAULT '0' COMMENT 'Chống brute-force, khóa sau N lần',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_OtpCode_User_Purpose` (`UserId`,`Purpose`,`IsUsed`),
  KEY `IX_OtpCode_ExpiresAt` (`ExpiresAt`) COMMENT 'Cho job dọn OTP hết hạn',
  CONSTRAINT `FK_OtpCode_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_OtpCode_Purpose` CHECK ((`Purpose` in (_utf8mb4'VerifyEmail',_utf8mb4'ResetPassword',_utf8mb4'Login2FA')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mã OTP đa mục đích';

-- Table: `permission`
CREATE TABLE `permission` (
  `Id` char(36) NOT NULL,
  `Code` varchar(80) NOT NULL COMMENT 'issue.create, sprint.close, ai.breakdown.request...',
  `Description` varchar(255) DEFAULT NULL,
  `Grouping` varchar(50) DEFAULT NULL COMMENT 'Nhóm hiển thị trên UI phân quyền',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Permission_Code` (`Code`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Danh mục hành động nhỏ nhất có thể cấp phép';

-- Table: `planningpokersession`
CREATE TABLE `planningpokersession` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `SprintId` char(36) DEFAULT NULL,
  `IssueId` char(36) NOT NULL,
  `Status` varchar(20) NOT NULL DEFAULT 'Voting',
  `FinalStoryPoints` decimal(4,1) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_Poker_Issue` (`IssueId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `planningpokervote`
CREATE TABLE `planningpokervote` (
  `Id` char(36) NOT NULL,
  `SessionId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `VoteValue` decimal(4,1) NOT NULL,
  `VotedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_PokerVote_User` (`SessionId`,`UserId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `priority`
CREATE TABLE `priority` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) DEFAULT NULL COMMENT 'SỬA: NULL = mức ưu tiên dùng chung toàn hệ thống; có giá trị = riêng project (khớp Mục 5.2)',
  `Name` varchar(40) NOT NULL,
  `Level` int NOT NULL COMMENT '1 = Highest ... 5 = Lowest',
  `ColorHex` char(7) NOT NULL DEFAULT '#6B778C',
  `IconKey` varchar(50) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_Priority_Project` (`ProjectId`,`Level`),
  KEY `IX_Priority_Name` (`Name`),
  CONSTRAINT `FK_Priority_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mức độ ưu tiên';

-- Table: `project`
CREATE TABLE `project` (
  `Id` char(36) NOT NULL,
  `OrgId` char(36) NOT NULL,
  `ProjectKey` varchar(10) NOT NULL COMMENT 'Mã viết tắt sinh issue key, VD "PROJ". `Key` là từ khóa MySQL nên đổi tên cột',
  `Name` varchar(200) NOT NULL,
  `Description` text,
  `CreatedByUserId` char(36) NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  `LeadUserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `IssueCounter` int NOT NULL DEFAULT '0' COMMENT 'BỔ SUNG: bộ đếm sinh IssueNumber (PROJ-1, PROJ-2...)',
  `IsArchived` tinyint(1) NOT NULL DEFAULT '0',
  `IsDeleted` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Project_Org_Key` (`OrgId`,`ProjectKey`),
  KEY `IX_Project_LeadUserId` (`LeadUserId`),
  KEY `IX_Project_Name` (`Name`),
  KEY `IX_Project_Org_Visible_Name` (`OrgId`,`IsDeleted`,`IsArchived`,`Name`),
  FULLTEXT KEY `FT_Project_Search` (`Name`,`Description`),
  CONSTRAINT `FK_Project_Organization` FOREIGN KEY (`OrgId`) REFERENCES `organization` (`Id`),
  CONSTRAINT `CK_Project_Key_Format` CHECK (regexp_like(`ProjectKey`,_utf8mb4'^[A-Z][A-Z0-9]{1,9}$'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Dự án - đơn vị chứa Sprint/Issue/Board/cấu hình workflow riêng';

-- Table: `projectbwmconfig`
CREATE TABLE `projectbwmconfig` (
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BestCriterion` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `WorstCriterion` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BestToOthersJson` text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `OthersToWorstJson` text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `UpdatedByUserId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci DEFAULT NULL,
  `UpdatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`ProjectId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `projectcomponent`
CREATE TABLE `projectcomponent` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `Name` varchar(150) NOT NULL COMMENT 'Backend API, Mobile App, Database...',
  `Description` varchar(500) DEFAULT NULL,
  `LeadUserId` char(36) DEFAULT NULL COMMENT 'XMOD -> User.Id. Dùng auto-suggest assignee',
  `DefaultSkillId` char(36) DEFAULT NULL COMMENT 'XMOD -> SkillCatalog.Id. AI ASSIGNMENT: skill mặc định của component',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_ProjectComponent_Name` (`ProjectId`,`Name`),
  KEY `IX_ProjectComponent_Name` (`Name`),
  CONSTRAINT `FK_ProjectComponent_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Tương đương Components của Jira';

-- Table: `projectdocument`
CREATE TABLE `projectdocument` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `ParentId` char(36) DEFAULT NULL,
  `Name` varchar(255) NOT NULL DEFAULT '',
  `RelativePath` varchar(1000) NOT NULL DEFAULT '',
  `IsDirectory` tinyint(1) NOT NULL DEFAULT '0',
  `Extension` varchar(20) DEFAULT NULL,
  `FileSize` bigint NOT NULL DEFAULT '0',
  `StoragePath` varchar(1000) DEFAULT NULL,
  `UploadedByUserId` char(36) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  `Title` varchar(250) NOT NULL DEFAULT '',
  `Content` longtext,
  `Status` varchar(20) NOT NULL DEFAULT 'Draft',
  `Version` int NOT NULL DEFAULT '1',
  `CreatedByUserId` char(36) NOT NULL DEFAULT 'e9d5ec22-c986-4f7f-8d06-b15264f8f47f',
  `ApprovedByUserId` char(36) DEFAULT NULL,
  PRIMARY KEY (`Id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `projectdocumentcomment`
CREATE TABLE `projectdocumentcomment` (
  `Id` char(36) NOT NULL,
  `DocumentId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `HighlightedText` text,
  `Content` text NOT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_DocComment_Doc` (`DocumentId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `projectinvitation`
CREATE TABLE `projectinvitation` (
  `Id` char(36) COLLATE utf8mb4_unicode_ci NOT NULL,
  `ProjectId` char(36) COLLATE utf8mb4_unicode_ci NOT NULL,
  `OrgId` char(36) COLLATE utf8mb4_unicode_ci NOT NULL,
  `Email` varchar(256) COLLATE utf8mb4_unicode_ci NOT NULL,
  `RoleName` varchar(80) COLLATE utf8mb4_unicode_ci NOT NULL,
  `RoleId` char(36) COLLATE utf8mb4_unicode_ci NOT NULL,
  `InvitedByUserId` char(36) COLLATE utf8mb4_unicode_ci NOT NULL,
  `Status` varchar(20) COLLATE utf8mb4_unicode_ci NOT NULL DEFAULT 'Pending',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `RespondedAt` datetime(6) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  KEY `idx_projectinvitation_project` (`ProjectId`),
  KEY `idx_projectinvitation_email` (`Email`),
  KEY `idx_projectinvitation_status` (`Status`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Table: `projectversion`
CREATE TABLE `projectversion` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `Name` varchar(60) NOT NULL COMMENT 'v1.2.0',
  `Description` varchar(500) DEFAULT NULL,
  `StartDate` date DEFAULT NULL,
  `ReleaseDate` date DEFAULT NULL,
  `IsReleased` tinyint(1) NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_ProjectVersion_Name` (`ProjectId`,`Name`),
  KEY `IX_ProjectVersion_Name` (`Name`),
  KEY `IX_ProjectVersion_Release` (`IsReleased`,`ReleaseDate`),
  CONSTRAINT `FK_ProjectVersion_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Tương đương Fix Version / Release của Jira';

-- Table: `refreshtoken`
CREATE TABLE `refreshtoken` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `TokenHash` char(64) NOT NULL COMMENT 'SHA-256 hex của refresh token',
  `ExpiresAt` datetime(6) NOT NULL,
  `IsRevoked` tinyint(1) NOT NULL DEFAULT '0',
  `ReplacedByTokenId` char(36) DEFAULT NULL COMMENT 'Chuỗi rotation - phát hiện token reuse attack',
  `CreatedByIp` varchar(45) DEFAULT NULL COMMENT 'IPv6-safe',
  `UserAgent` varchar(400) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_RefreshToken_Hash` (`TokenHash`),
  KEY `IX_RefreshToken_UserId` (`UserId`,`IsRevoked`),
  KEY `FK_RefreshToken_Replaced` (`ReplacedByTokenId`),
  KEY `IX_RefreshToken_ExpiresAt` (`ExpiresAt`),
  CONSTRAINT `FK_RefreshToken_Replaced` FOREIGN KEY (`ReplacedByTokenId`) REFERENCES `refreshtoken` (`Id`) ON DELETE SET NULL,
  CONSTRAINT `FK_RefreshToken_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Chỉ RefreshToken lưu DB; Access Token JWT tự-chứa nên không lưu';

-- Table: `role`
CREATE TABLE `role` (
  `Id` char(36) NOT NULL,
  `Name` varchar(80) NOT NULL,
  `Scope` varchar(20) NOT NULL COMMENT 'Phạm vi mặc định: System / Organization / Project',
  `IsSystem` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Vai trò hệ thống, không cho xóa',
  `Description` varchar(255) DEFAULT NULL,
  `IsPreset` tinyint(1) NOT NULL DEFAULT '0',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  `OrgId` char(36) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Role_Name` (`Name`),
  CONSTRAINT `CK_Role_Scope` CHECK ((`Scope` in (_utf8mb4'System',_utf8mb4'Organization',_utf8mb4'Project')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Danh mục vai trò RBAC';

-- Table: `rolepermission`
CREATE TABLE `rolepermission` (
  `RoleId` char(36) NOT NULL,
  `PermissionId` char(36) NOT NULL,
  PRIMARY KEY (`RoleId`,`PermissionId`),
  KEY `IX_RolePermission_PermissionId` (`PermissionId`),
  CONSTRAINT `FK_RolePermission_Permission` FOREIGN KEY (`PermissionId`) REFERENCES `permission` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_RolePermission_Role` FOREIGN KEY (`RoleId`) REFERENCES `role` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='N-N Role <-> Permission';

-- Table: `skillcatalog`
CREATE TABLE `skillcatalog` (
  `Id` char(36) NOT NULL,
  `Code` varchar(60) NOT NULL COMMENT 'dotnet, angular, sql, devops, testing...',
  `Name` varchar(120) NOT NULL,
  `Category` varchar(50) DEFAULT NULL COMMENT 'Backend / Frontend / Database / QA / DevOps / Design',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_SkillCatalog_Code` (`Code`),
  KEY `IX_SkillCatalog_Name` (`Name`),
  KEY `IX_SkillCatalog_Category_Name` (`Category`,`Name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Danh mục kỹ năng chuẩn hóa, dùng chung cho user và issue';

-- Table: `specstorylink`
CREATE TABLE `specstorylink` (
  `Id` char(36) NOT NULL,
  `DocumentId` char(36) NOT NULL,
  `IssueId` char(36) NOT NULL,
  `Excerpt` text,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_SpecStoryLink` (`DocumentId`,`IssueId`),
  KEY `IX_SpecStoryLink_Issue` (`IssueId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `sprint`
CREATE TABLE `sprint` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `Name` varchar(150) NOT NULL,
  `Goal` varchar(1000) DEFAULT NULL COMMENT 'Sprint Goal',
  `StartDate` date DEFAULT NULL,
  `EndDate` date DEFAULT NULL,
  `ActualStartAt` datetime(6) DEFAULT NULL COMMENT 'Thời điểm bấm Start thật',
  `ActualCompleteAt` datetime(6) DEFAULT NULL,
  `Status` varchar(20) NOT NULL DEFAULT 'Planned' COMMENT 'Planned / Active / Completed',
  `OrderIndex` int NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  `ActiveGuard` char(36) GENERATED ALWAYS AS (if((`Status` = _utf8mb4'Active'),`ProjectId`,NULL)) STORED,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_Sprint_OneActivePerProject` (`ActiveGuard`),
  KEY `IX_Sprint_Project_Status` (`ProjectId`,`Status`),
  KEY `IX_Sprint_Name` (`Name`),
  KEY `IX_Sprint_Project_Order` (`ProjectId`,`OrderIndex`),
  KEY `IX_Sprint_Status_EndDate` (`Status`,`EndDate`),
  KEY `IX_Sprint_Project_Dates` (`ProjectId`,`StartDate`,`EndDate`),
  CONSTRAINT `CK_Sprint_Dates` CHECK (((`EndDate` is null) or (`StartDate` is null) or (`EndDate` >= `StartDate`))),
  CONSTRAINT `CK_Sprint_Status` CHECK ((`Status` in (_utf8mb4'Planned',_utf8mb4'Active',_utf8mb4'Completed')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Chu kỳ Scrum. UNIQUE trên ActiveGuard ép ràng buộc 1 Sprint Active/Project';

-- Table: `sprintmembercapacity`
CREATE TABLE `sprintmembercapacity` (
  `Id` char(36) NOT NULL,
  `SprintId` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `CapacityPoints` decimal(9,2) DEFAULT NULL COMMENT 'Số point tối đa nhận được trong sprint này',
  `AvailableHours` decimal(7,2) DEFAULT NULL COMMENT 'Trừ nghỉ phép, họp, on-call',
  `Note` varchar(255) DEFAULT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_SprintCapacity` (`SprintId`,`UserId`),
  CONSTRAINT `FK_SprintCapacity_Sprint` FOREIGN KEY (`SprintId`) REFERENCES `sprint` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='BỔ SUNG - AI ASSIGNMENT: trần công suất từng người, tránh gán quá tải';

-- Table: `sprintmessage`
CREATE TABLE `sprintmessage` (
  `Id` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `SprintId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `UserId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `Content` text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `CreatedAt` datetime(6) NOT NULL,
  `UpdatedAt` datetime(6) DEFAULT NULL,
  `IsDeleted` tinyint(1) NOT NULL DEFAULT '0',
  PRIMARY KEY (`Id`),
  KEY `IX_SprintMessage_SprintId` (`SprintId`),
  KEY `IX_SprintMessage_UserId` (`UserId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `sprintretrospectivecard`
CREATE TABLE `sprintretrospectivecard` (
  `Id` char(36) NOT NULL,
  `SprintId` char(36) NOT NULL,
  `ColumnType` varchar(20) NOT NULL,
  `Content` text NOT NULL,
  `IsAnonymous` tinyint(1) NOT NULL DEFAULT '0',
  `AuthorUserId` char(36) NOT NULL,
  `VoteCount` int NOT NULL DEFAULT '0',
  `ConvertedToIssueId` char(36) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  KEY `IX_Retro_Sprint` (`SprintId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `sprintsnapshot`
CREATE TABLE `sprintsnapshot` (
  `Id` char(36) NOT NULL,
  `SprintId` char(36) NOT NULL,
  `SnapshotDate` date NOT NULL,
  `TotalPoints` decimal(9,2) NOT NULL DEFAULT '0.00' COMMENT 'BỔ SUNG: để vẽ được ideal line',
  `RemainingPoints` decimal(9,2) NOT NULL DEFAULT '0.00',
  `CompletedPoints` decimal(9,2) NOT NULL DEFAULT '0.00' COMMENT 'BỔ SUNG',
  `AddedPoints` decimal(9,2) NOT NULL DEFAULT '0.00' COMMENT 'BỔ SUNG: scope change trong sprint',
  `RemainingIssueCount` int NOT NULL DEFAULT '0',
  `TotalIssueCount` int NOT NULL DEFAULT '0',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_SprintSnapshot_Day` (`SprintId`,`SnapshotDate`) COMMENT 'Job chạy lại trong ngày không tạo dòng trùng',
  CONSTRAINT `FK_SprintSnapshot_Sprint` FOREIGN KEY (`SprintId`) REFERENCES `sprint` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Ảnh chụp hằng ngày cho Burndown - không thể tính on-the-fly';

-- Table: `user`
CREATE TABLE `user` (
  `Id` char(36) NOT NULL COMMENT 'GUID - PK toàn hệ thống',
  `Email` varchar(256) NOT NULL COMMENT 'Định danh đăng nhập chính',
  `NormalizedEmail` varchar(256) NOT NULL COMMENT 'Email viết HOA để so sánh không phân biệt hoa/thường',
  `PasswordHash` varchar(255) DEFAULT NULL COMMENT 'BCrypt/Argon2. NULL nếu tài khoản thuần OAuth',
  `IsEmailVerified` tinyint(1) NOT NULL DEFAULT '0',
  `IsActive` tinyint(1) NOT NULL DEFAULT '1' COMMENT 'Soft-disable, không xóa dữ liệu',
  `SecurityStamp` char(36) NOT NULL COMMENT 'Đổi giá trị này để vô hiệu toàn bộ token cũ',
  `LastLoginAt` datetime(6) DEFAULT NULL,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_User_NormalizedEmail` (`NormalizedEmail`),
  KEY `IX_User_Active_Created` (`IsActive`,`CreatedAt`),
  KEY `IX_User_LastLoginAt` (`LastLoginAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Tài khoản đăng nhập cốt lõi';

-- Table: `userperformancemetric`
CREATE TABLE `userperformancemetric` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `SprintId` char(36) DEFAULT NULL COMMENT 'XMOD -> Sprint.Id. NULL = số liệu tổng toàn project',
  `PeriodStart` date NOT NULL,
  `PeriodEnd` date NOT NULL,
  `AssignedIssueCount` int NOT NULL DEFAULT '0',
  `CompletedIssueCount` int NOT NULL DEFAULT '0',
  `CommittedPoints` decimal(9,2) NOT NULL DEFAULT '0.00',
  `CompletedPoints` decimal(9,2) NOT NULL DEFAULT '0.00',
  `AvgCycleTimeHours` decimal(9,2) DEFAULT NULL COMMENT 'Trung bình từ InProgress -> Done',
  `MedianCycleTimeHours` decimal(9,2) DEFAULT NULL COMMENT 'Median chống ảnh hưởng của outlier tốt hơn Avg',
  `OnTimeRatio` decimal(5,4) DEFAULT NULL COMMENT 'Tỉ lệ hoàn thành trước DueDate',
  `ReopenedCount` int NOT NULL DEFAULT '0' COMMENT 'Proxy cho chất lượng công việc',
  `EstimateAccuracyRatio` decimal(6,3) DEFAULT NULL COMMENT 'TimeSpent / OriginalEstimate',
  `CalculatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserPerfMetric` (`UserId`,`ProjectId`,`PeriodStart`,`PeriodEnd`),
  KEY `IX_UserPerfMetric_Sprint` (`SprintId`),
  KEY `IX_UserPerfMetric_Project_Period` (`ProjectId`,`PeriodEnd`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Feature "năng lực thực tế" cho AI phân phối task';

-- Table: `userprofile`
CREATE TABLE `userprofile` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `DisplayName` varchar(150) NOT NULL,
  `AvatarUrl` varchar(500) DEFAULT NULL,
  `PhoneNumber` varchar(30) DEFAULT NULL,
  `Timezone` varchar(64) NOT NULL DEFAULT 'Asia/Ho_Chi_Minh',
  `JobTitle` varchar(150) DEFAULT NULL COMMENT 'AI ASSIGNMENT: dùng cho cold-start người mới',
  `SeniorityLevel` varchar(20) DEFAULT NULL COMMENT 'Intern/Junior/Middle/Senior/Lead - cold-start',
  `YearsOfExperience` decimal(4,1) DEFAULT NULL COMMENT 'Cold-start khi chưa có log task',
  `Bio` text,
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserProfile_UserId` (`UserId`),
  KEY `IX_UserProfile_DisplayName` (`DisplayName`),
  KEY `IX_UserProfile_JobTitle` (`JobTitle`),
  FULLTEXT KEY `FT_UserProfile_Search` (`DisplayName`,`JobTitle`,`Bio`),
  CONSTRAINT `FK_UserProfile_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_UserProfile_Seniority` CHECK (((`SeniorityLevel` is null) or (`SeniorityLevel` in (_utf8mb4'Intern',_utf8mb4'Junior',_utf8mb4'Middle',_utf8mb4'Senior',_utf8mb4'Lead',_utf8mb4'Principal'))))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Thông tin cá nhân, tách khỏi bảng bảo mật User (1-1)';

-- Table: `userrecentvisit`
CREATE TABLE `userrecentvisit` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `Kind` varchar(20) NOT NULL,
  `ItemId` char(36) NOT NULL,
  `Title` varchar(500) NOT NULL,
  `Subtitle` varchar(500) NOT NULL DEFAULT '',
  `OrgId` char(36) NOT NULL,
  `VisitedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserRecentVisit` (`UserId`,`Kind`,`ItemId`),
  KEY `IX_UserRecentVisit_User` (`UserId`,`VisitedAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

-- Table: `userrole`
CREATE TABLE `userrole` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `RoleId` char(36) NOT NULL,
  `ScopeType` varchar(20) NOT NULL COMMENT 'System / Organization / Project',
  `ScopeId` char(36) DEFAULT NULL COMMENT 'XMOD: Id của Organization hoặc Project. NULL nếu ScopeType=System',
  `GrantedBy` char(36) DEFAULT NULL COMMENT 'Ai là người gán vai trò này',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  `ScopeKey` char(36) GENERATED ALWAYS AS (ifnull(`ScopeId`,_utf8mb4'00000000-0000-0000-0000-000000000000')) STORED,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserRole_Scoped` (`UserId`,`RoleId`,`ScopeType`,`ScopeKey`),
  KEY `IX_UserRole_Lookup` (`UserId`,`ScopeType`,`ScopeId`) COMMENT 'Truy vấn chính của AuthorizationHandler',
  KEY `IX_UserRole_Scope` (`ScopeType`,`ScopeId`) COMMENT 'Liệt kê thành viên của 1 project/org',
  KEY `FK_UserRole_Role` (`RoleId`),
  CONSTRAINT `FK_UserRole_Role` FOREIGN KEY (`RoleId`) REFERENCES `role` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_UserRole_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_UserRole_ScopeType` CHECK ((`ScopeType` in (_utf8mb4'System',_utf8mb4'Organization',_utf8mb4'Project')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Gán vai trò có phạm vi, thay cho OrgMember/ProjectMember riêng';

-- Table: `userskill`
CREATE TABLE `userskill` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL,
  `SkillId` char(36) NOT NULL,
  `ProficiencyLevel` tinyint NOT NULL DEFAULT '3' COMMENT '1..5 - do user tự khai hoặc lead đánh giá',
  `YearsOfExperience` decimal(4,1) DEFAULT NULL,
  `IsSelfDeclared` tinyint(1) NOT NULL DEFAULT '1' COMMENT '0 = đã được lead xác nhận, tin cậy hơn',
  `UpdatedAt` datetime(6) DEFAULT NULL ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserSkill` (`UserId`,`SkillId`),
  KEY `IX_UserSkill_SkillId` (`SkillId`,`ProficiencyLevel`),
  CONSTRAINT `FK_UserSkill_Skill` FOREIGN KEY (`SkillId`) REFERENCES `skillcatalog` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_UserSkill_User` FOREIGN KEY (`UserId`) REFERENCES `user` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_UserSkill_Level` CHECK ((`ProficiencyLevel` between 1 and 5))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='AI ASSIGNMENT: nguồn dữ liệu chính cho cold-start người mới vào project';

-- Table: `userworkloadsnapshot`
CREATE TABLE `userworkloadsnapshot` (
  `Id` char(36) NOT NULL,
  `UserId` char(36) NOT NULL COMMENT 'XMOD -> User.Id',
  `ProjectId` char(36) NOT NULL COMMENT 'XMOD -> Project.Id',
  `SprintId` char(36) DEFAULT NULL COMMENT 'XMOD -> Sprint.Id',
  `SnapshotDate` date NOT NULL,
  `OpenIssueCount` int NOT NULL DEFAULT '0',
  `InProgressCount` int NOT NULL DEFAULT '0',
  `OpenPoints` decimal(9,2) NOT NULL DEFAULT '0.00' COMMENT 'Tổng point chưa Done đang gánh',
  `InProgressPoints` decimal(9,2) NOT NULL DEFAULT '0.00',
  `OverdueCount` int NOT NULL DEFAULT '0',
  `CapacityPoints` decimal(9,2) DEFAULT NULL COMMENT 'Lấy từ SprintMemberCapacity',
  `UtilizationRatio` decimal(6,3) DEFAULT NULL COMMENT 'OpenPoints / CapacityPoints. > 1.0 = quá tải',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_UserWorkloadSnapshot` (`UserId`,`ProjectId`,`SnapshotDate`),
  KEY `IX_UserWorkload_Project_Date` (`ProjectId`,`SnapshotDate`),
  KEY `IX_UserWorkload_Sprint_Date` (`SprintId`,`SnapshotDate`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Hangfire job hằng ngày. Đây là feature "độ cân bằng khối lượng công việc" mà đề xuất nhắc tới';

-- Table: `workflowstatus`
CREATE TABLE `workflowstatus` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL,
  `Name` varchar(80) NOT NULL,
  `Category` varchar(50) NOT NULL,
  `ColorHex` char(7) NOT NULL DEFAULT '#8993A4',
  `OrderIndex` int NOT NULL DEFAULT '0',
  `IsInitial` tinyint(1) NOT NULL DEFAULT '0' COMMENT 'Trạng thái mặc định khi tạo issue mới',
  `IsDone` tinyint(1) NOT NULL DEFAULT '0',
  `IsActiveWork` tinyint(1) NOT NULL DEFAULT '0',
  `IsCanceled` tinyint(1) NOT NULL DEFAULT '0',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_WorkflowStatus_Name` (`ProjectId`,`Name`),
  KEY `IX_WorkflowStatus_Project_Order` (`ProjectId`,`OrderIndex`),
  KEY `IX_WorkflowStatus_Name` (`Name`),
  CONSTRAINT `FK_WorkflowStatus_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `CK_WorkflowStatus_Category` CHECK ((`Category` in (_utf8mb4'ToDo',_utf8mb4'InProgress',_utf8mb4'Done')))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Mỗi Project tự định nghĩa bộ trạng thái riêng';

-- Table: `workflowtransition`
CREATE TABLE `workflowtransition` (
  `Id` char(36) NOT NULL,
  `ProjectId` char(36) NOT NULL COMMENT 'BỔ SUNG: thiếu trong bản v2.0. Không có cột này phải JOIN 2 lần mới validate được',
  `FromStatusId` char(36) NOT NULL,
  `ToStatusId` char(36) NOT NULL,
  `Name` varchar(80) DEFAULT NULL COMMENT 'Tên nút bấm hiển thị, VD "Gửi review"',
  `RequiredPermissionCode` varchar(80) DEFAULT NULL COMMENT 'Chỉ role có quyền này mới được chuyển',
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_WorkflowTransition` (`ProjectId`,`FromStatusId`,`ToStatusId`),
  KEY `IX_WorkflowTransition_From` (`FromStatusId`),
  KEY `IX_WorkflowTransition_To` (`ToStatusId`),
  KEY `IX_WorkflowTransition_Name` (`Name`),
  CONSTRAINT `FK_WorkflowTransition_From` FOREIGN KEY (`FromStatusId`) REFERENCES `workflowstatus` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_WorkflowTransition_Project` FOREIGN KEY (`ProjectId`) REFERENCES `project` (`Id`) ON DELETE CASCADE,
  CONSTRAINT `FK_WorkflowTransition_To` FOREIGN KEY (`ToStatusId`) REFERENCES `workflowstatus` (`Id`),
  CONSTRAINT `CK_WorkflowTransition_NotSelf` CHECK ((`FromStatusId` <> `ToStatusId`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci ROW_FORMAT=DYNAMIC COMMENT='Luật chuyển trạng thái hợp lệ - chặn kéo thẳng ToDo -> Done';

-- View: `vw_aiassignmentaccuracy`
CREATE ALGORITHM=UNDEFINED SQL SECURITY DEFINER VIEW `vw_aiassignmentaccuracy` AS select `r`.`ProjectId` AS `ProjectId`,`r`.`Strategy` AS `Strategy`,cast(`r`.`CreatedAt` as date) AS `Day`,count(`d`.`Id`) AS `DecisionCount`,sum((case when (`d`.`Outcome` = 'Accepted') then 1 else 0 end)) AS `AcceptedCount`,sum((case when (`d`.`Outcome` = 'Overridden') then 1 else 0 end)) AS `OverriddenCount`,sum((case when (`d`.`WasReassignedLater` = 1) then 1 else 0 end)) AS `ReassignedLaterCount`,avg(`d`.`ActualCycleTimeHours`) AS `AvgCycleTimeHours` from (`aiassignmentrun` `r` join `aiassignmentdecision` `d` on((`d`.`RunId` = `r`.`Id`))) group by `r`.`ProjectId`,`r`.`Strategy`,cast(`r`.`CreatedAt` as date);

-- View: `vw_aibreakdownquality`
CREATE ALGORITHM=UNDEFINED SQL SECURITY DEFINER VIEW `vw_aibreakdownquality` AS select `l`.`ProjectId` AS `ProjectId`,`l`.`ModelId` AS `ModelId`,`l`.`PromptTemplateId` AS `PromptTemplateId`,cast(`l`.`CreatedAt` as date) AS `Day`,count(distinct `l`.`Id`) AS `RequestCount`,count(`t`.`Id`) AS `SuggestedTaskCount`,sum((case when (`t`.`UserAction` = 'Kept') then 1 else 0 end)) AS `KeptCount`,sum((case when (`t`.`UserAction` = 'Edited') then 1 else 0 end)) AS `EditedCount`,sum((case when (`t`.`UserAction` = 'Rejected') then 1 else 0 end)) AS `RejectedCount`,avg(`t`.`EditDistanceRatio`) AS `AvgEditDistance`,avg(`l`.`LatencyMs`) AS `AvgLatencyMs` from (`aigenerationlog` `l` left join `aisuggestedtask` `t` on((`t`.`AiGenerationLogId` = `l`.`Id`))) where (`l`.`Status` = 'Completed') group by `l`.`ProjectId`,`l`.`ModelId`,`l`.`PromptTemplateId`,cast(`l`.`CreatedAt` as date);

-- View: `vw_sprintvelocity`
CREATE ALGORITHM=UNDEFINED SQL SECURITY DEFINER VIEW `vw_sprintvelocity` AS select `s`.`ProjectId` AS `ProjectId`,`s`.`Id` AS `SprintId`,`s`.`Name` AS `SprintName`,`s`.`StartDate` AS `StartDate`,`s`.`EndDate` AS `EndDate`,coalesce(sum((case when (`ws`.`Category` = 'Done') then `i`.`StoryPoints` else 0 end)),0) AS `CompletedPoints`,coalesce(sum(`i`.`StoryPoints`),0) AS `CommittedPoints`,count(`i`.`Id`) AS `IssueCount` from ((`sprint` `s` left join `issue` `i` on(((`i`.`SprintId` = `s`.`Id`) and (`i`.`IsDeleted` = 0)))) left join `workflowstatus` `ws` on((`ws`.`Id` = `i`.`StatusId`))) where (`s`.`Status` = 'Completed') group by `s`.`ProjectId`,`s`.`Id`,`s`.`Name`,`s`.`StartDate`,`s`.`EndDate`;

-- View: `vw_useractiveworkload`
CREATE ALGORITHM=UNDEFINED SQL SECURITY DEFINER VIEW `vw_useractiveworkload` AS select `i`.`ProjectId` AS `ProjectId`,`i`.`SprintId` AS `SprintId`,`i`.`AssigneeId` AS `UserId`,count(0) AS `OpenIssueCount`,sum((case when (`ws`.`Category` = 'InProgress') then 1 else 0 end)) AS `InProgressCount`,coalesce(sum(`i`.`StoryPoints`),0) AS `OpenPoints`,coalesce(sum((case when (`ws`.`Category` = 'InProgress') then `i`.`StoryPoints` else 0 end)),0) AS `InProgressPoints`,sum((case when ((`i`.`DueDate` is not null) and (`i`.`DueDate` < curdate())) then 1 else 0 end)) AS `OverdueCount` from (`issue` `i` join `workflowstatus` `ws` on((`ws`.`Id` = `i`.`StatusId`))) where ((`i`.`IsDeleted` = 0) and (`i`.`AssigneeId` is not null) and (`ws`.`Category` <> 'Done')) group by `i`.`ProjectId`,`i`.`SprintId`,`i`.`AssigneeId`;

-- Trigger: `TRG_Issue_NoSelfParent_Insert`
DELIMITER ;;
CREATE TRIGGER `TRG_Issue_NoSelfParent_Insert` BEFORE INSERT ON `issue` FOR EACH ROW BEGIN
    IF NEW.`ParentId` IS NOT NULL AND NEW.`ParentId` = NEW.`Id` THEN
        SIGNAL SQLSTATE '45000'
            SET MESSAGE_TEXT = 'Issue cannot be its own parent';
    END IF;
END;;
DELIMITER ;

-- Trigger: `TRG_Issue_NoSelfParent_Update`
DELIMITER ;;
CREATE TRIGGER `TRG_Issue_NoSelfParent_Update` BEFORE UPDATE ON `issue` FOR EACH ROW BEGIN
    IF NEW.`ParentId` IS NOT NULL AND NEW.`ParentId` = NEW.`Id` THEN
        SIGNAL SQLSTATE '45000'
            SET MESSAGE_TEXT = 'Issue cannot be its own parent';
    END IF;
END;;
DELIMITER ;


-- =============================================================================
-- Bảng từ EF Core Migration DeliveryIntelligenceDbContext (20261111155420_AddAiDocumentChunks)
-- Sẵn sàng tạo tự động khi chạy `dotnet ef database update` cho DeliveryIntelligenceDbContext
-- =============================================================================
CREATE TABLE IF NOT EXISTS `AiDocumentChunk` (
  `Id` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL COMMENT 'XMOD -> Project.Id',
  `DocumentId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL COMMENT 'XMOD -> ProjectDocument.Id',
  `ChunkIndex` int NOT NULL,
  `DocumentName` varchar(500) NOT NULL,
  `Heading` varchar(500) DEFAULT NULL,
  `PageNumber` int DEFAULT NULL,
  `Content` mediumtext NOT NULL,
  `SourceVersion` char(64) NOT NULL COMMENT 'SHA-256 của phiên bản tài liệu + model + tham số chia đoạn',
  `EmbeddingModel` varchar(120) NOT NULL,
  `Dimensions` int NOT NULL,
  `Embedding` longblob NOT NULL COMMENT 'float32 little-endian, đã chuẩn hóa độ dài 1',
  `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`Id`),
  UNIQUE KEY `UQ_AiDocumentChunk_Document_Chunk` (`DocumentId`,`ChunkIndex`),
  KEY `IX_AiDocumentChunk_Project_Model` (`ProjectId`,`EmbeddingModel`),
  CONSTRAINT `CK_AiDocumentChunk_ChunkIndex` CHECK ((`ChunkIndex` >= 0)),
  CONSTRAINT `CK_AiDocumentChunk_Dimensions` CHECK ((`Dimensions` > 0))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci COMMENT='Đoạn tài liệu Spec Hub kèm vector embedding cho tìm kiếm ngữ nghĩa (RAG)';

SET FOREIGN_KEY_CHECKS = 1;