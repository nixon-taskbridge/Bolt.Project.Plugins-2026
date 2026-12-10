using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Taskbridge.BayCity.FieldService
{
    /// <summary>
    /// Recalculates the Minor PM visit sequence for Agreement Booking Dates (ABDs).
    ///
    /// Registration (recommended):
    ///   Entity: msdyn_agreementbookingdate
    ///   Create: PostOperation (40), Asynchronous
    ///   Update: PostOperation (40), Asynchronous; filtering attributes:
    ///           msdyn_bookingdate, msdyn_bookingsetup
    ///   Delete: PostOperation (40), Asynchronous; PreImage named "PreImage"
    ///           containing msdyn_bookingsetup
    ///   Update PreImage: named "PreImage" containing msdyn_bookingsetup
    ///
    /// Notes:
    /// - Create/Update may execute while system is generating ABDs in batches.
    ///   Recalculation is idempotent, but asynchronous jobs can overlap. Verify after
    ///   generation completes; consider a serialized reconciliation job if needed.
    /// - This implementation orders by msdyn_bookingdate, then record ID as a stable
    ///   tie-breaker. Confirm whether equal-date ABDs are valid in your process.
    /// - Deleting/moving an older ABD will renumber later ABDs in the same service year.
    /// - Only ABDs in the same ABS are compared; Processed ABDs are included.
    /// - The algorithm uses calendar anniversary boundaries, not 365-day divisions.
    /// - DateTime.Kind / time zone behavior must be verified for your Dataverse
    ///   column behaviors. We use the Date component as returned by the SDK.
    /// </summary>
    public sealed class AgreementBookingDateMinorSequence : IPlugin
    {
        private const string AbdTable = "msdyn_agreementbookingdate";
        private const string AbsTable = "msdyn_agreementbookingsetup";
        private const string AgreementTable = "msdyn_agreement";
        private const string WorkOrderTypeTable = "msdyn_workordertype";

        private const string AbdSetupLookup = "msdyn_bookingsetup";
        private const string AbdBookingDate = "msdyn_bookingdate";
        private const string AbdMinorSequence = "tb_minorvisitnumber";
        private const string AbsAgreementLookup = "msdyn_agreement";
        private const string AbsWorkOrderTypeLookup = "msdyn_workordertype";
        private const string AgreementInitialServiceDate = "tb_initialservicedate";
        private const string AgreementFrequency = "tb_servicefrequency";
        private const string WorkOrderTypeName = "msdyn_name";

        private const int Annual = 126700000;
        private const int SemiAnnual = 126700001;
        private const int Monthly = 126700002;
        private const int Quarterly = 126700003;
        private const int BiWeekly = 126700004;
        private const int Weekly = 126700005;

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            if (!string.Equals(context.PrimaryEntityName, AbdTable, StringComparison.OrdinalIgnoreCase) ||
                context.Stage != 40 ||
                !(context.MessageName.Equals("Create", StringComparison.OrdinalIgnoreCase) ||
                  context.MessageName.Equals("Update", StringComparison.OrdinalIgnoreCase) ||
                  context.MessageName.Equals("Delete", StringComparison.OrdinalIgnoreCase)))
                return;

            // Protect against accidental registration on the sequence column itself.
            // The condition ensures that our plug-in recalculates the Minor sequence only when an ABD's Booking Date or Booking Setup is included in an update.
            if (context.MessageName.Equals("Update", StringComparison.OrdinalIgnoreCase) &&
                context.InputParameters.Contains("Target") &&
                context.InputParameters["Target"] is Entity updateTarget &&
                !updateTarget.Contains(AbdBookingDate) && !updateTarget.Contains(AbdSetupLookup))
            {
                trace.Trace("Update did not change booking date or booking setup. Skip.");
                return;
            }

            try
            {
                var affectedSetups = new HashSet<Guid>(); //empty Collection that stores unique GUIDs. this is when ABD is moved from one ABS to another ABS

                // On Update/Delete, PreImage identifies the previous ABS.
                // This ensures we recalculate the old ABS when an ABD is moved.
                if (context.PreEntityImages.Contains("PreImage")) //delete or if ABS is updated
                {
                    AddSetupId(context.PreEntityImages["PreImage"], affectedSetups);
                }

                // On Create/Update, retrieve the saved ABD, not just Target.
                // Target may contain only changed fields and no setup lookup.
                if (!context.MessageName.Equals("Delete", StringComparison.OrdinalIgnoreCase))
                {
                    Guid abdId = context.PrimaryEntityId;
                    if (abdId == Guid.Empty && context.InputParameters.Contains("Target") &&
                        context.InputParameters["Target"] is Entity target)
                        abdId = target.Id;

                    if (abdId == Guid.Empty)
                        throw new InvalidPluginExecutionException("ABD ID was not available.");

                    var savedAbd = service.Retrieve(AbdTable, abdId, new ColumnSet(AbdSetupLookup));
                    AddSetupId(savedAbd, affectedSetups);
                }

                foreach (var setupId in affectedSetups)
                {
                    RecalculateForSetup(service, trace, setupId);
                }
            }
            catch (Exception ex)
            {
                trace.Trace("AgreementBookingDateMinorSequence failed: {0}", ex);
                throw new InvalidPluginExecutionException(
                    "Unable to recalculate Minor PM sequence numbers. See Plugin Trace Log.", ex);
            }
        }

        private static void AddSetupId(Entity abd, ISet<Guid> ids)
        {
            var setup = abd.GetAttributeValue<EntityReference>(AbdSetupLookup);
            if (setup != null && setup.Id != Guid.Empty)
                ids.Add(setup.Id);
        }

        private static void RecalculateForSetup(IOrganizationService service, ITracingService trace, Guid setupId)
        {
            var setup = service.Retrieve(
                AbsTable, setupId, new ColumnSet(AbsWorkOrderTypeLookup, AbsAgreementLookup));

            var typeRef = setup.GetAttributeValue<EntityReference>(AbsWorkOrderTypeLookup);
            var agreementRef = setup.GetAttributeValue<EntityReference>(AbsAgreementLookup);
            if (typeRef == null || agreementRef == null)
            {
                trace.Trace("ABS {0}: missing Work Order Type or Agreement; skipping.", setupId);
                return;
            }

            var type = service.Retrieve(WorkOrderTypeTable, typeRef.Id, new ColumnSet(WorkOrderTypeName));
            var typeName = type.GetAttributeValue<string>(WorkOrderTypeName)?.Trim();
            if (!string.Equals(typeName, "Minor PM", StringComparison.OrdinalIgnoreCase))
            {
                trace.Trace("ABS {0}: type '{1}' is not Minor PM; skipping.", setupId, typeName);
                return;
            }

            var agreement = service.Retrieve(
                AgreementTable, agreementRef.Id,
                new ColumnSet(AgreementInitialServiceDate, AgreementFrequency));

            var frequency = agreement.GetAttributeValue<OptionSetValue>(AgreementFrequency);
            if (frequency == null)
            {
                trace.Trace("Agreement {0}: frequency missing; skipping.", agreementRef.Id);
                return;
            }

            if (frequency.Value == Annual || frequency.Value == SemiAnnual)
            {
                trace.Trace("Agreement {0}: Annual/Semi-Annual; skipping.", agreementRef.Id);
                return;
            }

            if (frequency.Value != Monthly && frequency.Value != Quarterly &&
                frequency.Value != BiWeekly && frequency.Value != Weekly)
            {
                trace.Trace("Agreement {0}: unsupported frequency {1}; skipping.", agreementRef.Id, frequency.Value);
                return;
            }

            DateTime? initialServiceDate = agreement.GetAttributeValue<DateTime?>(AgreementInitialServiceDate);
            if (!initialServiceDate.HasValue)
            {
                trace.Trace("Agreement {0}: initial service date missing; skipping.", agreementRef.Id);
                return;
            }
            DateTime anchor = initialServiceDate.Value.Date;

            // Get all ABDs for this ABS. Do NOT filter on state/status:
            // historical Processed dates are necessary for correct numbering.
            var dates = GetAllBookingDates(service, setupId);
            trace.Trace("ABS {0}: {1} ABDs found; initial service date {2:yyyy-MM-dd}.",
                setupId, dates.Count, anchor);

            // The year number is relative to the agreement's initial service date.
            // Each group is independently numbered from 1.
            var groups = dates
                .Where(e => e.GetAttributeValue<DateTime?>(AbdBookingDate).HasValue)
                .Select(e => new
                {
                    Record = e,
                    ScheduledDate = e.GetAttributeValue<DateTime>(AbdBookingDate).Date
                })
                .Where(x => x.ScheduledDate >= anchor)
                .GroupBy(x => GetServiceYearIndex(anchor, x.ScheduledDate))
                .OrderBy(g => g.Key);

            int updated = 0;
            foreach (var group in groups)
            {
                int sequence = 0;
                foreach (var item in group.OrderBy(x => x.ScheduledDate).ThenBy(x => x.Record.Id))
                {
                    sequence++;
                    int? current = item.Record.GetAttributeValue<int?>(AbdMinorSequence);
                    if (current == sequence)
                        continue;

                    var patch = new Entity(AbdTable, item.Record.Id);
                    patch[AbdMinorSequence] = sequence;
                    service.Update(patch);
                    updated++;

                    trace.Trace("ABD {0}: service year {1}, date {2:yyyy-MM-dd}, {3} -> {4}.",
                        item.Record.Id, group.Key + 1, item.ScheduledDate,
                        current.HasValue ? current.Value.ToString() : "null", sequence);
                }
            }

            trace.Trace("ABS {0}: recalculation complete; {1} ABDs updated.", setupId, updated);
        }

        private static List<Entity> GetAllBookingDates(IOrganizationService service, Guid setupId)
        {
            var results = new List<Entity>();
            var query = new QueryExpression(AbdTable)
            {
                ColumnSet = new ColumnSet(AbdBookingDate, AbdMinorSequence),
                PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
            };
            query.Criteria.AddCondition(AbdSetupLookup, ConditionOperator.Equal, setupId);
            query.AddOrder(AbdBookingDate, OrderType.Ascending);
            query.AddOrder("msdyn_agreementbookingdateid", OrderType.Ascending);

            while (true)
            {
                var page = service.RetrieveMultiple(query);
                results.AddRange(page.Entities);
                if (!page.MoreRecords)
                    break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
            return results;
        }

        /// <summary>
        /// Returns zero-based service year index, based on successive anniversaries.
        /// E.g. anchor 2026-11-15: year 0 is [2026-11-15, 2027-11-15).
        /// Uses AddYears so leap years are handled by .NET calendar rules.
        /// </summary>
        private static int GetServiceYearIndex(DateTime anchor, DateTime scheduledDate)
        {
            if (scheduledDate < anchor)
                throw new ArgumentOutOfRangeException(nameof(scheduledDate));

            int years = scheduledDate.Year - anchor.Year;
            if (anchor.AddYears(years) > scheduledDate)
                years--;
            return years;
        }
    }
}
