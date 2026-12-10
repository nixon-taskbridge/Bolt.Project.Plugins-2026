/// <summary>
/// Calculates pricing totals for a single Agreement Booking Incident.
///
/// This method performs the following:
/// 1. Retrieves the Incident record.
/// 2. Determines how many Major and Minor visits occur during the agreement.
/// 3. Retrieves all child Products and Services for this Incident.
/// 4. Calculates the price/cost for a single visit.
/// 5. Multiplies those values by the number of Major or Minor visits.
/// 6. Updates the Incident with the calculated totals.
/// </summary>

using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Taskbridge.BayCity.FieldService
{
    public class AgreementBookingIncidentPricing : IPlugin
    {
        // ABI Product/service fields
        private const string IncidentTable =  "msdyn_agreementbookingincident";
        private const string ProductTable =  "msdyn_agreementbookingproduct";
        private const string ServiceTable =  "msdyn_agreementbookingservice";
        private const string IncidentLookup =  "msdyn_agreementbookingincident";
        private const string ServiceFrequencyField =  "tb_servicefrequency";
        private const string ServiceDurationField =   "tb_serviceduration";
        private const string ServiceTypeField =  "tb_servicetype";
        private const string ChildTotalSellField =  "tb_totalsellprice";
        private const string ChildTotalCostField = "tb_totalcost";

        // ABI  fields — 
        private const string ProductTotalPriceField =  "tb_productstotalprice";
        private const string ProductTotalCostField =  "tb_productstotalcost";
        private const string ServiceTotalPriceField = "tb_servicetotalprice";
        private const string ServiceTotalCostField ="tb_servicetotalcost";
        private const string PerMajorField = "tb_permajor";
        private const string PerMinorField = "tb_perminor";
        private const string perServiceField = "tb_singleserviceprice"; // instead of using 3 different fields ,  its better to use 1 perservice field.
        private const string perServiceCostField = "tb_singleservicecost";
        private const string TotalSellField = "tb_totalprice";
        private const string TotalCostField ="tb_totalcost";
        private const string MarginAmountField = "tb_marginamount";
        private const string MarginPercentageField = "tb_marginpercentage";
        private const string MajorQuantityField = "tb_numberofmajors";
        private const string MinorQuantityField ="tb_numberofminors";
        private const string ServiceField = "tb_service";
        private const string SummaryLookupField = "tb_agreementassetpricingsummary";
        private const string AnnualPriceField = "tb_annualprice";
        private const string AnnualCostField = "tb_annualcost";

        private const int ServiceTypeMajor = 126700000;
        private const int ServiceTypeMinor = 126700001;
        private const int ServiceTypeOther = 126700002; //ATS.LoadBank, Fuel Polish 

        private const int FrequencyAnnual = 126700000;
        private const int FrequencySemiAnnual = 126700001;
        private const int FrequencyQuarterly = 126700003;
        private const int FrequencyMonthly = 126700002;

        // Agreement Asset Pricing Summary
        private const string SummaryTable = "tb_agreementassetpricingsummary";
        private const string SummaryServicePriceField = "tb_serviceprice";
        private const string SummaryServiceCostField = "tb_servicecost";
        private const string SummaryLoadbankPriceField = "tb_loadbanktestprice";
        private const string SummaryLoadbankCostField = "tb_loadbanktestcost";
        private const string SummaryFuelPolishPriceField = "tb_fuelpolishprice";
        private const string SummaryFuelPolishCostField = "tb_fuelpolishcost";
        private const string SummaryAtsPriceField = "tb_atsprice";
        private const string SummaryAtsCostField = "tb_atscost";
        private const string SummaryTotalAmountField = "tb_totalamount";
        private const string SummaryTotalCostField = "tb_totalcost";
        private const string SummaryMarginField = "tb_margin";
        private const string SummaryMarginPercentageField = "tb_margin1";
        private const string SummaryAnnualPriceField = "tb_annualprice";
        private const string SummaryAnnualCostField = "tb_annualcost";

        // Service Choice values
        private const int ServicePM = 126700000;
        private const int ServiceKD = 126700001;
        private const int ServiceLoadbank1Hour = 126700002;
        private const int ServiceLoadbank2Hour = 126700003;
        private const int ServiceLoadbank4Hour = 126700004;
        private const int ServiceATS = 126700005;
        private const int ServiceFuelPolish = 126700006;

        public void Execute(IServiceProvider serviceProvider)
        {
            ITracingService tracingService =
                (ITracingService)serviceProvider.GetService(
                    typeof(ITracingService));

            IPluginExecutionContext context =
                (IPluginExecutionContext)serviceProvider.GetService(
                    typeof(IPluginExecutionContext));

            IOrganizationServiceFactory serviceFactory =
                (IOrganizationServiceFactory)serviceProvider.GetService(
                    typeof(IOrganizationServiceFactory));

            IOrganizationService service =
                serviceFactory.CreateOrganizationService(context.UserId);

            try
            {
                tracingService.Trace( "AgreementBookingIncidentPricing started. " + "Message={0}, Entity={1}, Stage={2}, Depth={3}", context.MessageName,context.PrimaryEntityName,context.Stage,context.Depth);

                if (context.Depth > 2)
                {
                    tracingService.Trace("Exiting because Depth > 2.");
                    return;
                }

                Guid incidentId = GetIncidentId(context, tracingService);

                if (incidentId == Guid.Empty)
                {
                    tracingService.Trace("Agreement Booking Incident ID was not found.");

                    return;
                }

                CalculateIncidentTotals(incidentId,service, tracingService);
            }
            catch (Exception ex)
            {
                tracingService.Trace( "AgreementBookingIncidentPricing exception: {0}", ex);

                throw new InvalidPluginExecutionException("An error occurred while calculating Agreement Booking Incident pricing.", ex);
            }
        }

        private static Guid GetIncidentId(IPluginExecutionContext context,ITracingService tracingService)
        {
            /*
             * Plug-in registered directly on Incident Update.
             */
            if (string.Equals( context.PrimaryEntityName, IncidentTable,StringComparison.OrdinalIgnoreCase))
            {
                if (context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity incidentTarget)
                {
                    return incidentTarget.Id;
                }

                return context.PrimaryEntityId;
            }

            /*
             * Product or Service Delete:
             * Read the Incident lookup from PreImage.
             */
            if (string.Equals(context.MessageName, "Delete", StringComparison.OrdinalIgnoreCase))
            {
                if (context.PreEntityImages.Contains("PreImage"))
                {
                    Entity preImage =
                        context.PreEntityImages["PreImage"];

                    return preImage
                        .GetAttributeValue<EntityReference>(
                            IncidentLookup)
                        ?.Id ?? Guid.Empty;
                }

                tracingService.Trace("PreImage was not found for Delete.");

                return Guid.Empty;
            }

            /*
             * Product or Service Create/Update:
             * Prefer PostImage.
             */
            if (context.PostEntityImages.Contains("PostImage"))
            {
                Entity postImage =  context.PostEntityImages["PostImage"];

                Guid postIncidentId =   postImage.GetAttributeValue<EntityReference>(IncidentLookup)?.Id ?? Guid.Empty;

                if (postIncidentId != Guid.Empty)
                {
                    return postIncidentId;
                }
            }

            /*
             * Fallback to Target.
             */
            if (context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)
            {
                return target.GetAttributeValue<EntityReference>(IncidentLookup)?.Id ?? Guid.Empty;
            }

            return Guid.Empty;
        }

        private static void CalculateIncidentTotals(Guid incidentId, IOrganizationService service,ITracingService tracingService)
        {
            // Retrieve the current Agreement Booking Incident.
            //
            // We need:
            // 1. Service Frequency (Annual, Quarterly, Monthly, etc.)
            // 2. Service Duration (1–5 years)
            // 3. Service Type (Major or Minor)
            //
            // These three fields determine how many visits
            // occur over the life of the agreement.
            Entity incident = service.Retrieve(IncidentTable,incidentId, new ColumnSet(ServiceFrequencyField, ServiceDurationField,ServiceTypeField, ServiceField, SummaryLookupField));

            OptionSetValue frequencyOption =incident.GetAttributeValue<OptionSetValue>( ServiceFrequencyField);

            OptionSetValue durationOption =incident.GetAttributeValue<OptionSetValue>(ServiceDurationField);

            OptionSetValue serviceTypeOption = incident.GetAttributeValue<OptionSetValue>(ServiceTypeField);

            OptionSetValue serviceOption = incident.GetAttributeValue<OptionSetValue>(ServiceField); //PM,KD,ATS ,FuelPolish ,Loadbank

            // Service and Duration are required for all pricing.
            if (serviceOption == null || durationOption == null)
            {
                tracingService.Trace("Service or Service Duration is missing.");
                return;
            }
                  

            // Convert the Service Duration option set
            // into the number of years.
            // Example:
            // "3 Years" -> 3

            int serviceYears =  MapServiceDurationOptionsetToYears(durationOption.Value);

            if (serviceYears <= 0)
            {
                tracingService.Trace("Invalid Service Duration option: {0}", durationOption.Value);
                return;
            }

            int serviceValue = serviceOption.Value; //PM,KD,ATS ,FuelPolish ,Loadbank

            bool isPmKd =        serviceValue == ServicePM ||   serviceValue == ServiceKD; // PM / KD use Frequency + Major/Minor logic.

            // Loadbank / ATS / Fuel Polish occur once per agreement year.
            bool isAnnualService =    serviceValue == ServiceLoadbank1Hour ||
                                                    serviceValue == ServiceLoadbank2Hour ||
                                                    serviceValue == ServiceLoadbank4Hour ||
                                                    serviceValue == ServiceATS ||
                                                    serviceValue == ServiceFuelPolish;

            if (!isPmKd && !isAnnualService)
            {
                tracingService.Trace("Unsupported Service value: {0}", serviceValue);
                return;
            }


            // GET CHILD PRODUCT / SERVICE TOTALS
            // Child totals represent ONE service visit.

            var productTotals = GetChildTotals(   service,ProductTable,incidentId);

            var serviceTotals = GetChildTotals(  service,  ServiceTable,incidentId);

            // Child totals represent the price and cost for one visit.
            decimal productPricePerVisit =  productTotals.TotalSell;

            decimal productCostPerVisit =   productTotals.TotalCost;

            decimal servicePricePerVisit =  serviceTotals.TotalSell;

            decimal serviceCostPerVisit =   serviceTotals.TotalCost;

            // Total sell price for one service occurrence.
            decimal perVisitSell =        productPricePerVisit + servicePricePerVisit;

            // Total cost for one Major or Minor visit.
           decimal perVisitCost =        productCostPerVisit + serviceCostPerVisit;

            // DETERMINE MULTIPLIER
         
            // One generic per-service price for PM/KD/LBT/ATS/Fuel Polish.
            decimal perService = perVisitSell;
            decimal perServiceCost = perVisitCost;
            int multiplier; //total years
            int annualMultiplier;//single year
            // PM / KD
            //
            // Uses existing Agreement frequency rules.
            //
            // Annual:
            // Major = Years
            //
            // Semi Annual:
            // Major = Years
            // Minor = Years
            //
            // Quarterly:
            // Major = Years
            // Minor = Years * 3
            //
            // Monthly:
            // Existing rule preserved.

            if (isPmKd)
            {
                if (frequencyOption == null || serviceTypeOption == null)
                {
                    tracingService.Trace(
                        "PM/KD requires Service Frequency and Service Type.");

                    return;
                }

                var quantity = CalculateMajorMinorQty(  tracingService, frequencyOption.Value, serviceYears);

                int noOfMajors = quantity.majorQty;
                int noOfMinors = quantity.minorQty;
                int noOfMajorsPerYear = quantity.majorQtyPerYear;
                int noOfMinorsPerYear = quantity.minorQtyPerYear;

                if (noOfMajors == 0 && noOfMinors == 0)
                {
                    tracingService.Trace("No Major/Minor quantity calculated. Frequency={0}, Years={1}", frequencyOption.Value, serviceYears);
                    return;
                }

                if (serviceTypeOption.Value == ServiceTypeMajor)
                {
                    multiplier = noOfMajors;
                    annualMultiplier = noOfMajorsPerYear;
                    //perMajor = perVisitSell;
                }
                else if (serviceTypeOption.Value == ServiceTypeMinor)
                {
                    multiplier = noOfMinors;
                    annualMultiplier = noOfMinorsPerYear;
                   // perMinor = perVisitSell;
                }
                else
                {
                    tracingService.Trace("Unsupported PM/KD Service Type: {0}", serviceTypeOption.Value);

                    return;
                }

                tracingService.Trace( "PM/KD Pricing: Service={0}, Years={1}, Frequency={2}, MajorQty={3}, MinorQty={4}, Multiplier={5}", serviceValue,serviceYears,
                    frequencyOption.Value,
                    noOfMajors,
                    noOfMinors,
                    multiplier);
            }
            // LOADBANK / ATS / FUEL POLISH
            //
            // Always one service per agreement year.
            //
            // Frequency is ignored.
            // Service Type is ignored.
            //
            // Example:
            // 3 Year Agreement = 3 Services

            else
            {
                multiplier = serviceYears;
                annualMultiplier = 1;
                tracingService.Trace(
                    "Annual Service Pricing: Service={0}, Years={1}, Multiplier={2}, AnnualMultiplier={3}",
                    serviceValue,
                    serviceYears,
                    multiplier,
                    annualMultiplier);
            }

            // CALCULATE CONTRACT TOTALS
            // Multiply each per-visit value by the applicable service quantity.

            decimal productTotalPrice =   productPricePerVisit * multiplier;

            decimal productTotalCost = productCostPerVisit * multiplier;

            decimal serviceTotalPrice =  servicePricePerVisit * multiplier;

            decimal serviceTotalCost =   serviceCostPerVisit * multiplier;


            decimal productAnnualPrice = productPricePerVisit * annualMultiplier;

            decimal productAnnualCost = productCostPerVisit * annualMultiplier;

            decimal serviceAnnualPrice = servicePricePerVisit * annualMultiplier;

            decimal serviceAnnualCost = serviceCostPerVisit * annualMultiplier;


            decimal totalSell =      productTotalPrice + serviceTotalPrice;

            decimal totalCost =     productTotalCost + serviceTotalCost;

            decimal marginAmount =   totalSell - totalCost;

            decimal marginPercentage =   totalSell == 0  ? 0: Math.Round(marginAmount / totalSell * 100,2, MidpointRounding.AwayFromZero);

            decimal annualSell = productAnnualPrice + serviceAnnualPrice;

            decimal annualCost = productAnnualCost + serviceAnnualCost;

            Entity incidentUpdate =   new Entity( IncidentTable,incidentId);

         //   incidentUpdate[MajorQuantityField] = noOfMajors;

         //   incidentUpdate[MinorQuantityField] =  noOfMinors;

            incidentUpdate[ProductTotalPriceField] =  new Money(productTotalPrice);

            incidentUpdate[ProductTotalCostField] =   new Money(productTotalCost);

            incidentUpdate[ServiceTotalPriceField] = new Money(serviceTotalPrice);

            incidentUpdate[ServiceTotalCostField] =  new Money(serviceTotalCost);

            incidentUpdate[TotalSellField] =         new Money(totalSell);

            incidentUpdate[TotalCostField] =        new Money(totalCost);

            incidentUpdate[AnnualCostField] = new Money(annualCost);

            incidentUpdate[AnnualPriceField] = new Money(annualSell);

            incidentUpdate[MarginAmountField] =      new Money(marginAmount);

            incidentUpdate[MarginPercentageField] =     marginPercentage;

          //  incidentUpdate[PerMajorField] =   new Money(perMajor);

           // incidentUpdate[PerMinorField] =  new Money(perMinor);

            incidentUpdate[perServiceField] = new Money(perService);

            incidentUpdate[perServiceCostField] = new Money(perServiceCost);

            service.Update(incidentUpdate);

            tracingService.Trace( "Agreement Booking Incident updated successfully.");

            EntityReference summary = incident.GetAttributeValue<EntityReference>(SummaryLookupField);

            if (summary != null) CalculateAssetPricingSummary(summary.Id, service, tracingService);
            else tracingService.Trace("Agreement Asset Pricing Summary is not linked to this ABI. Summary pricing skipped.");
        }

        /// <summary>
        /// Retrieves all Products or Services
        /// for a single Agreement Booking Incident
        /// and returns the total Sell Price
        /// and Total Cost.
        ///
        /// Each child record already contains:
        ///
        /// tb_totalsellprice
        /// tb_totalcost
        ///
        /// No calculations are performed here.
        /// The method simply sums the values.
        /// </summary>
        private static (decimal TotalSell, decimal TotalCost)  GetChildTotals( IOrganizationService service,  string childTableName, Guid incidentId)
        {
            QueryExpression query = new QueryExpression(childTableName)
                {
                    ColumnSet = new ColumnSet(
                        ChildTotalSellField,
                        ChildTotalCostField)
                };

            query.Criteria.AddCondition(  IncidentLookup,  ConditionOperator.Equal, incidentId);

            EntityCollection records = service.RetrieveMultiple(query);

            decimal totalSell = 0;
            decimal totalCost = 0;

            foreach (Entity record in records.Entities)
            {
                totalSell +=  record.GetAttributeValue<Money>(ChildTotalSellField)?.Value ?? 0;

                totalCost +=  record.GetAttributeValue<Money>(ChildTotalCostField)?.Value ?? 0;
            }

            return ( totalSell, totalCost);
        }


        // Calculate how many Major and Minor visits
        // occur during the agreement.
        //
        // Example:
        //
        // Quarterly + 3 Years
        //
        // Major Visits = 3
        // Minor Visits = 9
        //annualQty is no.of major or minors per year.For Quarterly type i.e 3 minors and 1 major per year.
        // These values will later be used as multipliers.
        private static ( int majorQty, int minorQty, int majorQtyPerYear, int minorQtyPerYear) CalculateMajorMinorQty(ITracingService tracingService,int serviceFrequency, int serviceDuration)
        {
            switch (serviceFrequency)
            {
                case FrequencyAnnual:
                    return (serviceDuration, 0, 1, 0);

                case FrequencySemiAnnual:
                    return (serviceDuration, serviceDuration, 1, 1);

                case FrequencyQuarterly:
                    return (serviceDuration, serviceDuration * 3, 1, 3);

                case FrequencyMonthly:
                    /*
                     * Preserves your existing Agreement plug-in rule:
                     * monthly visits are all treated as Major.
                     */
                    return (serviceDuration * 12, 0, 12, 0);

                default:
                    tracingService.Trace("Unknown Service Frequency: {0}",serviceFrequency);

                    return ( 0, 0, 0, 0);
            }
        }

        private static int MapServiceDurationOptionsetToYears(int durationOptionSetValue)
        {
            switch (durationOptionSetValue)
            {
                case 126700000:
                    return 1;

                case 126700001:
                    return 2;

                case 126700002:
                    return 3;

                case 126700003:
                    return 4;

                case 126700004:
                    return 5;

                default:
                    return 0;
            }
        }


        // AGREEMENT ASSET PRICING SUMMARY      

        private static void CalculateAssetPricingSummary(Guid summaryId, IOrganizationService service, ITracingService tracingService)
        {
            tracingService.Trace("Calculating Agreement Asset Pricing Summary. SummaryId={0}", summaryId);

            QueryExpression query = new QueryExpression(IncidentTable) { ColumnSet = new ColumnSet(ServiceField, TotalSellField, TotalCostField, AnnualPriceField,AnnualCostField) };
            query.Criteria.AddCondition(SummaryLookupField, ConditionOperator.Equal, summaryId);
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            EntityCollection incidents = service.RetrieveMultiple(query);

            decimal servicePrice = 0m;
            decimal serviceCost = 0m;
            decimal loadbankPrice = 0m;
            decimal loadbankCost = 0m;
            decimal atsPrice = 0m;
            decimal atsCost = 0m;
            decimal fuelPolishPrice = 0m;
            decimal fuelPolishCost = 0m;
            decimal annualSell = 0m;
            decimal annualCost = 0m;

            foreach (Entity incident in incidents.Entities)
            {
                OptionSetValue serviceOption = incident.GetAttributeValue<OptionSetValue>(ServiceField);
                if (serviceOption == null) continue;

                decimal sell = incident.GetAttributeValue<Money>(TotalSellField)?.Value ?? 0m;
                decimal cost = incident.GetAttributeValue<Money>(TotalCostField)?.Value ?? 0m;

                 annualSell += incident.GetAttributeValue<Money>(AnnualPriceField)?.Value ?? 0m;
                 annualCost += incident.GetAttributeValue<Money>(AnnualCostField)?.Value ?? 0m;

                if (serviceOption.Value == ServicePM || serviceOption.Value == ServiceKD)
                {
                    servicePrice += sell;
                    serviceCost += cost;
                }
                else if (serviceOption.Value == ServiceLoadbank1Hour || serviceOption.Value == ServiceLoadbank2Hour || serviceOption.Value == ServiceLoadbank4Hour)
                {
                    loadbankPrice += sell;
                    loadbankCost += cost;
                }
                else if (serviceOption.Value == ServiceATS)
                {
                    atsPrice += sell;
                    atsCost += cost;
                }
                else if (serviceOption.Value == ServiceFuelPolish)
                {
                    fuelPolishPrice += sell;
                    fuelPolishCost += cost;
                }
            }

            decimal totalAmount = servicePrice + loadbankPrice + atsPrice + fuelPolishPrice;
            decimal totalCost = serviceCost + loadbankCost + atsCost + fuelPolishCost;
            decimal margin = totalAmount - totalCost;
            decimal marginPercentage = totalAmount == 0m ? 0m : Math.Round((margin / totalAmount) * 100m, 2, MidpointRounding.AwayFromZero);

            Entity update = new Entity(SummaryTable, summaryId);
            update[SummaryServicePriceField] = new Money(servicePrice);
            update[SummaryServiceCostField] = new Money(serviceCost);
            update[SummaryLoadbankPriceField] = new Money(loadbankPrice);
            update[SummaryLoadbankCostField] = new Money(loadbankCost);
            update[SummaryAtsPriceField] = new Money(atsPrice);
            update[SummaryAtsCostField] = new Money(atsCost);
            update[SummaryFuelPolishPriceField] = new Money(fuelPolishPrice);
            update[SummaryFuelPolishCostField] = new Money(fuelPolishCost);
            update[SummaryTotalAmountField] = new Money(totalAmount);
            update[SummaryTotalCostField] = new Money(totalCost);
            update[SummaryMarginField] = new Money(margin);
            update[SummaryMarginPercentageField] = marginPercentage;
            update[SummaryAnnualPriceField] = annualSell;
            update[SummaryAnnualCostField] = annualCost;
            service.Update(update);

           tracingService.Trace("AAPS RESULT: ABI Count={0}, Service={1}/{2}, Loadbank={3}/{4}, FuelPolish={5}/{6}, ATS={7}/{8}, Total={9}/{10}, Margin={11}, Margin%={12}", incidents.Entities.Count, servicePrice, serviceCost, loadbankPrice, loadbankCost, fuelPolishPrice, fuelPolishCost, atsPrice, atsCost, totalAmount, totalCost, margin, marginPercentage);
        }
    }
}