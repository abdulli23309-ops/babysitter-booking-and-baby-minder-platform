using System.Collections.Generic;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    /// <summary>
    /// Centralizes authorization checks separating:
    /// 1) General child-guardian access (GetAccessibleChildIds / ParentCanAccessChild)
    ///    used by guardian-capable features such as soothing playback / monitoring.
    /// 2) Strict parent / approved co-parent family authority
    ///    (GetBookingAuthorizedChildIds / ParentOrCoParentCanAccessChild /
    ///    GetAccessibleJobIds / ParentCanAccessJob / ParentCanAccessJobId)
    ///    which verifies primary ownership OR an approved FamilyMember record with
    ///    MemberRole IN ('Primary', 'CoParent') in the child's primary parent's family.
    ///    Emergency-only ChildGuardian links (e.g. Uncle/Aunt) are NOT granted
    ///    parent-dashboard booking visibility or booking-management authority.
    /// </summary>
    public static class GuardianAccessHelper
    {
        public static HashSet<int> GetAccessibleChildIds(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0)
                return new HashSet<int>();

            var ids = db.Database.SqlQuery<int>(
                @"SELECT DISTINCT c.Child_ID
                  FROM Child c
                  WHERE c.IsDeleted = 0
                    AND (
                        c.Parent_ID = @p0
                        OR EXISTS (
                            SELECT 1 FROM ChildGuardian cg
                            WHERE cg.Child_ID = c.Child_ID
                              AND cg.Parent_ID = @p0
                              AND cg.IsDeleted = 0
                        )
                    )",
                parentId).ToList();

            return new HashSet<int>(ids);
        }

        public static bool ParentCanAccessChild(BabySitterBooking_and_BabyMinderEntities db, int parentId, int childId)
        {
            if (db == null || parentId <= 0 || childId <= 0)
                return false;

            int match = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM Child c
                  WHERE c.Child_ID = @p0
                    AND c.IsDeleted = 0
                    AND (
                        c.Parent_ID = @p1
                        OR EXISTS (
                            SELECT 1 FROM ChildGuardian cg
                            WHERE cg.Child_ID = c.Child_ID
                              AND cg.Parent_ID = @p1
                              AND cg.IsDeleted = 0
                        )
                    )",
                childId, parentId).FirstOrDefault();

            return match > 0;
        }

        /// <summary>
        /// Returns child IDs for which <paramref name="parentId"/> has explicit
        /// primary-parent or approved family co-parent authority. Excludes
        /// emergency-only ChildGuardian links (such as Uncle/Aunt).
        /// </summary>
        public static HashSet<int> GetBookingAuthorizedChildIds(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0)
                return new HashSet<int>();

            var ids = db.Database.SqlQuery<int>(
                @"SELECT DISTINCT c.Child_ID
                  FROM Child c
                  WHERE c.IsDeleted = 0
                    AND (
                        c.Parent_ID = @p0
                        OR EXISTS (
                            SELECT 1
                            FROM dbo.FamilyAccount fa
                            INNER JOIN dbo.FamilyMember fm ON fm.Family_ID = fa.Family_ID
                            WHERE fa.PrimaryParent_ID = c.Parent_ID
                              AND fa.IsDeleted = 0
                              AND fm.Parent_ID = @p0
                              AND fm.IsDeleted = 0
                              AND fm.Status = N'Approved'
                              AND fm.MemberRole IN (N'Primary', N'CoParent')
                        )
                    )",
                parentId).ToList();

            return new HashSet<int>(ids);
        }

        /// <summary>
        /// Returns true when <paramref name="parentId"/> is the child's primary
        /// parent or an approved Primary/CoParent FamilyMember in that family.
        /// </summary>
        public static bool ParentOrCoParentCanAccessChild(BabySitterBooking_and_BabyMinderEntities db, int parentId, int childId)
        {
            if (db == null || parentId <= 0 || childId <= 0)
                return false;

            int match = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM Child c
                  WHERE c.Child_ID = @p0
                    AND c.IsDeleted = 0
                    AND (
                        c.Parent_ID = @p1
                        OR EXISTS (
                            SELECT 1
                            FROM dbo.FamilyAccount fa
                            INNER JOIN dbo.FamilyMember fm ON fm.Family_ID = fa.Family_ID
                            WHERE fa.PrimaryParent_ID = c.Parent_ID
                              AND fa.IsDeleted = 0
                              AND fm.Parent_ID = @p1
                              AND fm.IsDeleted = 0
                              AND fm.Status = N'Approved'
                              AND fm.MemberRole IN (N'Primary', N'CoParent')
                        )
                    )",
                childId, parentId).FirstOrDefault();

            return match > 0;
        }

        /// <summary>
        /// Returns job IDs visible on the parent /my-jobs dashboard and authorized
        /// for parent/co-parent booking management. Emergency-only ChildGuardian
        /// links do NOT grant access.
        /// </summary>
        public static HashSet<int> GetAccessibleJobIds(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0)
                return new HashSet<int>();

            var ids = db.Database.SqlQuery<int>(
                @"SELECT DISTINCT j.Job_ID
                  FROM Job j
                  WHERE j.IsDeleted = 0
                    AND (
                        j.Parent_ID = @p0
                        OR EXISTS (
                            SELECT 1
                            FROM Child c
                            INNER JOIN dbo.FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID AND fa.IsDeleted = 0
                            INNER JOIN dbo.FamilyMember fm ON fm.Family_ID = fa.Family_ID
                            WHERE c.IsDeleted = 0
                              AND fm.Parent_ID = @p0
                              AND fm.IsDeleted = 0
                              AND fm.Status = N'Approved'
                              AND fm.MemberRole IN (N'Primary', N'CoParent')
                              AND (
                                  c.Child_ID = j.Child_ID
                                  OR EXISTS (
                                      SELECT 1 FROM JobChildren jc
                                      WHERE jc.Job_ID = j.Job_ID
                                        AND jc.Child_ID = c.Child_ID
                                        AND jc.IsDeleted = 0
                                  )
                              )
                        )
                    )",
                parentId).ToList();

            return new HashSet<int>(ids);
        }

        public static bool ParentCanAccessJob(BabySitterBooking_and_BabyMinderEntities db, int parentId, Job job)
        {
            if (job == null || job.IsDeleted || parentId <= 0)
                return false;

            if (job.Parent_ID == parentId)
                return true;

            return ParentCanAccessJobId(db, parentId, job.Job_ID);
        }

        public static bool ParentCanAccessJobId(BabySitterBooking_and_BabyMinderEntities db, int parentId, int jobId)
        {
            if (db == null || parentId <= 0 || jobId <= 0)
                return false;

            int match = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM Job j
                  WHERE j.Job_ID = @p0
                    AND j.IsDeleted = 0
                    AND (
                        j.Parent_ID = @p1
                        OR EXISTS (
                            SELECT 1
                            FROM Child c
                            INNER JOIN dbo.FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID AND fa.IsDeleted = 0
                            INNER JOIN dbo.FamilyMember fm ON fm.Family_ID = fa.Family_ID
                            WHERE c.IsDeleted = 0
                              AND fm.Parent_ID = @p1
                              AND fm.IsDeleted = 0
                              AND fm.Status = N'Approved'
                              AND fm.MemberRole IN (N'Primary', N'CoParent')
                              AND (
                                  c.Child_ID = j.Child_ID
                                  OR EXISTS (
                                      SELECT 1 FROM JobChildren jc
                                      WHERE jc.Job_ID = j.Job_ID
                                        AND jc.Child_ID = c.Child_ID
                                        AND jc.IsDeleted = 0
                                  )
                              )
                        )
                    )",
                jobId, parentId).FirstOrDefault();

            return match > 0;
        }
    }
}
