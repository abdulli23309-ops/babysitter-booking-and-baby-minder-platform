using System;
using System.Collections.Generic;
using System.Web.Http.Dependencies;
using WebApplication2.Controllers;
using WebApplication2.Services.Implementations;
using WebApplication2.Services.Interfaces;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SimpleDependencyResolver : IDependencyResolver
    {
        public IDependencyScope BeginScope()
        {
            return new RequestScope();
        }

        public object GetService(Type serviceType)
        {
            if (serviceType == typeof(MatchingController))
                return new MatchingController(new AvailabilityService(), new MatchingService(), new RecurringAvailabilityService());
            if (serviceType == typeof(ParentController))
                return new ParentController(new AccountService(), new ChildService(), new JobService(), new JobInvitationService());
            if (serviceType == typeof(BabysitterController))
                return new BabysitterController(new AccountService());
            if (serviceType == typeof(ChildrenController))
                return new ChildrenController(new ChildService());
            if (serviceType == typeof(JobsController))
                return new JobsController(new JobService());
            if (serviceType == typeof(BidsController))
                return new BidsController(new BidService());
            if (serviceType == typeof(ReviewController))
                return new ReviewController(new ReviewService());
            if (serviceType == typeof(NotificationsController))
                return new NotificationsController(new NotificationService());
            if (serviceType == typeof(MonitoringController))
                return new MonitoringController(new MonitoringService(), new CryIncidentService(), new GuardianConnectionService());
            if (serviceType == typeof(ImageController))
                return new ImageController(new ImageService());
            if (serviceType == typeof(IAvailabilityService)) return new AvailabilityService();
            if (serviceType == typeof(IRecurringAvailabilityService)) return new RecurringAvailabilityService();
            if (serviceType == typeof(IMatchingService)) return new MatchingService();
            if (serviceType == typeof(IAccountService)) return new AccountService();
            if (serviceType == typeof(IChildService)) return new ChildService();
            if (serviceType == typeof(IJobService)) return new JobService();
            if (serviceType == typeof(IBidService)) return new BidService();
            if (serviceType == typeof(IReviewService)) return new ReviewService();
            if (serviceType == typeof(INotificationService)) return new NotificationService();
        if (serviceType == typeof(FamilyController))
            return new FamilyController(new FamilyService(), new CryEscalationService(), new SoothingMediaService());
        if (serviceType == typeof(IFamilyService)) return new FamilyService();
        if (serviceType == typeof(ICryEscalationService)) return new CryEscalationService();
        if (serviceType == typeof(ISoothingMediaService)) return new SoothingMediaService();
        return null;
        }

        public IEnumerable<object> GetServices(Type serviceType)
        {
            return new List<object>();
        }

        public void Dispose()
        {
        }
    }

    public class RequestScope : IDependencyScope, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;

        public RequestScope(bool ownsContext = true)
        {
            _db = new BabySitterBooking_and_BabyMinderEntities();
            _ownsContext = ownsContext;
        }

        public object GetService(Type serviceType)
        {
            if (serviceType == typeof(JobService) || serviceType == typeof(IJobService))
                return new JobService();
            if (serviceType == typeof(JobInvitationService) || serviceType == typeof(IJobInvitationService))
                return new JobInvitationService(_db, ownsContext: false);
            if (serviceType == typeof(BidService) || serviceType == typeof(IBidService))
                return new BidService();
            if (serviceType == typeof(BookingConsistencyHelper) || serviceType == typeof(IBookingConsistency))
                return new BookingConsistencyHelper(_db, new AvailabilityEvaluator(_db, ownsContext: false, featureEnabledOverride: null));
            if (serviceType == typeof(ParentController))
            {
                var accountService = new AccountService();
                var childService = new ChildService();
                var jobService = new JobService(_db, ownsContext: false);
                var invitationService = new JobInvitationService(_db, ownsContext: false);
                return new ParentController(accountService, childService, jobService, invitationService);
            }
            if (serviceType == typeof(JobsController))
                return new JobsController(new JobService(_db, ownsContext: false));
            if (serviceType == typeof(BidsController))
                return new BidsController(new BidService(_db, ownsContext: false));
            if (serviceType == typeof(JobInvitationsController))
                return new JobInvitationsController(new JobInvitationService(_db, ownsContext: false));
            if (serviceType == typeof(SitterInvitationsController))
                return new SitterInvitationsController(new JobInvitationService(_db, ownsContext: false));

            if (serviceType == typeof(MatchingController))
                return new MatchingController(new AvailabilityService(), new MatchingService(), new RecurringAvailabilityService());
            if (serviceType == typeof(BabysitterController))
                return new BabysitterController(new AccountService());
            if (serviceType == typeof(ChildrenController))
                return new ChildrenController(new ChildService());
            if (serviceType == typeof(ReviewController))
                return new ReviewController(new ReviewService());
            if (serviceType == typeof(NotificationsController))
                return new NotificationsController(new NotificationService());
            if (serviceType == typeof(MonitoringController))
                return new MonitoringController(new MonitoringService(), new CryIncidentService(), new GuardianConnectionService());
            if (serviceType == typeof(ImageController))
                return new ImageController(new ImageService());

            if (serviceType == typeof(IAvailabilityService)) return new AvailabilityService();
            if (serviceType == typeof(IRecurringAvailabilityService)) return new RecurringAvailabilityService();
            if (serviceType == typeof(IMatchingService)) return new MatchingService();
            if (serviceType == typeof(IAccountService)) return new AccountService();
            if (serviceType == typeof(IChildService)) return new ChildService();
            if (serviceType == typeof(IRecurringRuleService)) return new RecurringRuleService();
            if (serviceType == typeof(IReviewService)) return new ReviewService();
            if (serviceType == typeof(INotificationService)) return new NotificationService();
            if (serviceType == typeof(FamilyController))
            {
                return new FamilyController(new FamilyService(_db, ownsContext: false),
                    new CryEscalationService(_db, ownsContext: false),
                    new SoothingMediaService(_db, ownsContext: false));
            }
            if (serviceType == typeof(IFamilyService)) return new FamilyService(_db, ownsContext: false);
            if (serviceType == typeof(ICryEscalationService)) return new CryEscalationService(_db, ownsContext: false);
            if (serviceType == typeof(ISoothingMediaService)) return new SoothingMediaService(_db, ownsContext: false);

            return null;
        }

        public IEnumerable<object> GetServices(Type serviceType)
        {
            return new List<object>();
        }

        public void Dispose()
        {
            if (_ownsContext && _db != null)
                _db.Dispose();
        }
    }
}
