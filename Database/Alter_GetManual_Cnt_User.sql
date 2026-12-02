/* Manuals page filter counts (New, Favourites, My approval, To review): counted over the manuals of the tree
   (not deleted), the same way the tree filters them. Run on the HQ database. */
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
ALTER PROCEDURE [dbo].[GetManual_Cnt_User]
	@UserID VARCHAR(30)
AS
BEGIN
	SET NOCOUNT ON;

	DECLARE @ApprovalCnt int, @ReviewCnt int, @AckCnt int, @NewCnt int, @FavouriteCnt int

	/* The manuals of the tree (not deleted), as in GetManual_TreeViewList_Filtered,
	   so the counts match what each filter on the Manuals page shows. */
	SELECT DISTINCT V.DM_ManualID
	INTO #Tree
	FROM VW_DM_ManualVersions V
	WHERE V.IsDeleted = 0

	SELECT @NewCnt = Count(DISTINCT DM_ManualID)
	FROM VW_DM_ManualVersions
	WHERE DM_StatusID = 100
		AND DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @FavouriteCnt = Count(DISTINCT DM_ManualID)
	FROM [dbo].[VW_DM_ManualUserFavourite_Active]
	WHERE UserId = @UserID
		AND DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @AckCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual_ToAck_HQ H
		JOIN HQ_Users U ON H.HQ_UsersID = U.HQ_UsersID
	WHERE U.UserID = @UserID
		AND NOT EXISTS (SELECT * FROM DM_Manual_UserAck A WHERE DM_ManualID = H.DM_ManualID AND A.UserID = U.UserID)
		AND H.DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @ApprovalCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual M
		JOIN HQ_Users U ON M.NextApproval_HQRole = U.Role AND M.NextApproval_HQDept = U.HQDept
	WHERE U.UserID = @UserID AND M.DM_StatusID != 100
		AND M.DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @ReviewCnt = Count(DISTINCT DM_ManualID)
	FROM DM_Manual M
		JOIN DM_ApprovalAndMailSetup A ON M.Approval_FlowID = A.FlowID
		JOIN HQ_Users U ON A.UserRole = U.Role AND A.HQDept = U.HQDept
	WHERE U.UserID = @UserID AND M.DM_StatusID = 100
		AND M.DM_ManualID IN (SELECT DM_ManualID FROM #Tree)

	SELECT @NewCnt AS NewCnt, @ApprovalCnt AS ApprovalCnt, @ReviewCnt AS ReviewCnt, @AckCnt AS AckCnt, @FavouriteCnt AS FavouriteCnt

END
GO

-- exec [dbo].[GetManual_Cnt_User] 'TEST'
