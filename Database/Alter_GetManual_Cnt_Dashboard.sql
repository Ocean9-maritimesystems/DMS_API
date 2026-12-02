/* Dashboard manual counts: Released, Pending approval and Drafts counted over the manuals of the tree
   (not deleted), the same way the Manuals page filters count them. Run on the HQ database. */
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
ALTER PROCEDURE [dbo].[GetManual_Cnt_Dashboard]
	@UserID VARCHAR(30)
AS
BEGIN
	SET NOCOUNT ON;

	DECLARE @NewCnt int, @ToApproveCnt int, @ReleasedCnt int, @ToAckCnt int,
		    @FavouriteCnt int, @UserToAckCnt int, @UserToApproveCnt int, @UserToReviewCnt int

	/* The manuals of the tree (not deleted), one row each with the version the tree shows,
	   as in GetManual_TreeViewList_Filtered, so the counts match the Manuals page filters. */
	SELECT X.DM_ManualID, X.DM_StatusID
	INTO #Tree
	FROM (
		SELECT V.DM_ManualID, V.DM_StatusID,
			   ROW_NUMBER() OVER (PARTITION BY V.DM_ManualID
								  ORDER BY CASE WHEN V.IsActive IN (1, 2) THEN 0 ELSE 1 END, V.Version DESC) AS Rn
		FROM VW_DM_ManualVersions V
		WHERE V.IsDeleted = 0
	) X
	WHERE X.Rn = 1

	SELECT @NewCnt = Count(DISTINCT DM_ManualID)
	FROM VW_DM_ManualVersions
	WHERE DM_StatusID = 100
		AND DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @ToAckCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual_ToAck_HQ H
		JOIN HQ_Users U ON H.HQ_UsersID = U.HQ_UsersID
	WHERE NOT EXISTS (SELECT * FROM DM_Manual_UserAck A WHERE DM_ManualID = H.DM_ManualID AND A.UserID = U.UserID)
		AND H.DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	/* Waiting for approval at any step (after Draft, before Released) */
	SELECT @ToApproveCnt = Count(DISTINCT M.DM_ManualID)
	FROM DM_Manual M
		JOIN #Tree T ON T.DM_ManualID = M.DM_ManualID
	WHERE M.DM_StatusID > 100 AND M.DM_StatusID < 150

	/* Released: the manual, or the version the tree shows, is released */
	SELECT @ReleasedCnt = Count(DISTINCT T.DM_ManualID)
	FROM #Tree T
		JOIN DM_Manual M ON M.DM_ManualID = T.DM_ManualID
	WHERE M.DM_StatusID >= 150 OR T.DM_StatusID >= 150

	SELECT @FavouriteCnt = Count(DISTINCT DM_ManualID)
	FROM [dbo].[VW_DM_ManualUserFavourite_Active]
	WHERE UserId = @UserID

	SELECT @UserToAckCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual_ToAck_HQ H
		JOIN HQ_Users U ON H.HQ_UsersID = U.HQ_UsersID
	WHERE U.UserID = @UserID
		AND NOT EXISTS (SELECT * FROM DM_Manual_UserAck A WHERE DM_ManualID = H.DM_ManualID AND A.UserID = U.UserID)

	SELECT @UserToApproveCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual M
		JOIN HQ_Users U ON M.NextApproval_HQRole = U.Role AND M.NextApproval_HQDept = U.HQDept
	WHERE U.UserID = @UserID AND M.DM_StatusID != 100

	SELECT @UserToReviewCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual M
		JOIN DM_ApprovalAndMailSetup A ON M.Approval_FlowID = A.FlowID
		JOIN HQ_Users U ON A.UserRole = U.Role AND A.HQDept = U.HQDept
	WHERE U.UserID = @UserID AND M.DM_StatusID = 100

	SELECT @NewCnt AS NewCnt, @ToApproveCnt AS ToApproveCnt, @ReleasedCnt AS ReleasedCnt, @ToAckCnt AS ToAckCnt,
		   @UserToApproveCnt As UserToApproveCnt, @UserToReviewCnt AS UserToReviewCnt, @UserToAckCnt AS UserToAckCnt, @FavouriteCnt AS FavouriteCnt

END
GO

-- exec [dbo].[GetManual_Cnt_Dashboard] 'Test'
