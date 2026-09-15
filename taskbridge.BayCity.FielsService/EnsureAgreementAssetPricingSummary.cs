using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace taskbridge.BayCity.FieldService
{
    /// <summary>
    /// Ensures one Agreement Asset Pricing Summary exists for each
    /// Agreement + Customer Asset combination.
    ///
    /// The plug-in supports two events:
    ///
    /// 1. Customer Asset associated to Agreement (N:N)
    ///    - Creates the Agreement Asset Pricing Summary ahead of time.
    ///
    /// 2. Agreement Booking Incident created
    ///    - Finds or creates the Agreement Asset Pricing Summary.
    ///    - Links the ABI to the Summary.
    ///
    /// Registration 1:
    /// Message         : Associate
    /// Stage           : PostOperation
    /// Mode            : Synchronous
    /// Execution Order : 10
    ///
    /// Registration 2:
    /// Entity          : msdyn_agreementbookingincident
    /// Message         : Create
    /// Stage           : PostOperation
    /// Mode            : Synchronous
    /// Execution Order : 10
    /// </summary>
    public class EnsureAgreementAssetPricingSummary : IPlugin
    {
        // =========================================================
        // TABLES
        // =========================================================

        private const string AbiTable = "msdyn_agreementbookingincident";
        private const string SummaryTable = "tb_agreementassetpricingsummary";
        private const string AgreementTable = "msdyn_agreement";
        private const string CustomerAssetTable = "msdyn_customerasset";


        // =========================================================
        // N:N RELATIONSHIP
        // =========================================================

        private const string AgreementCustomerAssetRelationship = "tb_msdyn_agreement_msdyn_customerasset_msdyn_customerasset";


        // =========================================================
        // ABI FIELDS
        // =========================================================

        private const string AgreementField = "msdyn_agreement";
        private const string CustomerAssetField = "msdyn_customerasset";
        private const string SummaryLookupField = "tb_agreementassetpricingsummary";


        // =========================================================
        // SUMMARY FIELDS
        // =========================================================

        private const string SummaryNameField = "tb_name";
        private const string SummaryAgreementField = "tb_agreement";
        private const string SummaryCustomerAssetField = "tb_customerasset";


        // =========================================================
        // NAME FIELDS
        // =========================================================

        private const string AgreementNameField = "msdyn_name";
        private const string CustomerAssetNameField = "msdyn_name";


        // =========================================================
        // EXECUTE
        // =========================================================

        public void Execute(IServiceProvider serviceProvider)
        {
            IPluginExecutionContext context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            ITracingService tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            IOrganizationServiceFactory factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            IOrganizationService service = factory.CreateOrganizationService(context.UserId);

            try
            {
                tracing.Trace("EnsureAgreementAssetPricingSummary START. Message={0}, Entity={1}, Stage={2}, Depth={3}", context.MessageName, context.PrimaryEntityName, context.Stage, context.Depth);

                // Plug-in should only run PostOperation.
                if (context.Stage != 40) return;


                // =====================================================
                // N:N ASSOCIATE
                //
                // Agreement ↔ Customer Asset
                //
                // Create the Summary before an ABI exists.
                // =====================================================

                if (string.Equals(context.MessageName, "Associate", StringComparison.OrdinalIgnoreCase))
                {
                    HandleAssociation(context, service, tracing);
                    return;
                }


                // =====================================================
                // ABI CREATE
                //
                // Safety net:
                // - Find existing Summary.
                // - Create it if somehow missing.
                // - Link ABI to Summary.
                // =====================================================

                if (string.Equals(context.MessageName, "Create", StringComparison.OrdinalIgnoreCase) && context.PrimaryEntityName == AbiTable)
                {
                    HandleAbiCreate(context, service, tracing);
                    return;
                }
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                tracing.Trace("EnsureAgreementAssetPricingSummary ERROR: {0}", ex);
                throw new InvalidPluginExecutionException("An error occurred while ensuring the Agreement Asset Pricing Summary.", ex);
            }
        }


        // =========================================================
        // HANDLE N:N ASSOCIATION
        //
        // Dataverse Associate provides:
        //
        // Target
        // RelatedEntities
        // Relationship
        //
        // Normally:
        // Target = Agreement
        // RelatedEntities = Customer Assets
        //
        // The reverse direction is also supported here.
        // =========================================================

        private static void HandleAssociation(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            if (!context.InputParameters.Contains("Relationship") || !context.InputParameters.Contains("Target") || !context.InputParameters.Contains("RelatedEntities")) return;

            Relationship relationship = context.InputParameters["Relationship"] as Relationship;

            if (relationship == null || !string.Equals(relationship.SchemaName, AgreementCustomerAssetRelationship, StringComparison.OrdinalIgnoreCase)) return;

            EntityReference target = context.InputParameters["Target"] as EntityReference;
            EntityReferenceCollection relatedEntities = context.InputParameters["RelatedEntities"] as EntityReferenceCollection;

            if (target == null || relatedEntities == null || relatedEntities.Count == 0) return;

            tracing.Trace("Agreement/Customer Asset association detected. Relationship={0}, Target={1}, RelatedCount={2}", relationship.SchemaName, target.LogicalName, relatedEntities.Count);


            // =====================================================
            // AGREEMENT IS TARGET
            //
            // Agreement
            //    ↓
            // Customer Asset(s)
            // =====================================================

            if (target.LogicalName == AgreementTable)
            {
                foreach (EntityReference customerAsset in relatedEntities)
                {
                    if (customerAsset.LogicalName != CustomerAssetTable) continue;

                    Guid summaryId = EnsureSummary(service, target, customerAsset, tracing);

                    tracing.Trace("Summary ensured from N:N Associate. Agreement={0}, CustomerAsset={1}, Summary={2}", target.Id, customerAsset.Id, summaryId);
                }

                return;
            }


            // =====================================================
            // CUSTOMER ASSET IS TARGET
            //
            // Customer Asset
            //    ↓
            // Agreement(s)
            //
            // Included so the plug-in works regardless of which
            // side initiated the association.
            // =====================================================

            if (target.LogicalName == CustomerAssetTable)
            {
                foreach (EntityReference agreement in relatedEntities)
                {
                    if (agreement.LogicalName != AgreementTable) continue;

                    Guid summaryId = EnsureSummary(service, agreement, target, tracing);

                    tracing.Trace("Summary ensured from reverse N:N Associate. Agreement={0}, CustomerAsset={1}, Summary={2}", agreement.Id, target.Id, summaryId);
                }
            }
        }


        // =========================================================
        // HANDLE ABI CREATE
        //
        // Existing behavior:
        // Find/Create Summary and link ABI.
        // =========================================================

        private static void HandleAbiCreate(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            Entity abi = service.Retrieve(AbiTable, context.PrimaryEntityId, new ColumnSet(AgreementField, CustomerAssetField, SummaryLookupField));

            EntityReference agreement = abi.GetAttributeValue<EntityReference>(AgreementField);
            EntityReference customerAsset = abi.GetAttributeValue<EntityReference>(CustomerAssetField);
            EntityReference existingSummary = abi.GetAttributeValue<EntityReference>(SummaryLookupField);


            // ABI already linked. Nothing else to do.
            if (existingSummary != null)
            {
                tracing.Trace("ABI already has Agreement Asset Pricing Summary. SummaryId={0}", existingSummary.Id);
                return;
            }


            if (agreement == null || customerAsset == null)
            {
                throw new InvalidPluginExecutionException("Agreement and Customer Asset are required to create the Agreement Asset Pricing Summary.");
            }


            // Normally the Summary already exists because it was created
            // when the Customer Asset was associated with the Agreement.
            //
            // If it does not exist, create it as a fallback.
            Guid summaryId = EnsureSummary(service, agreement, customerAsset, tracing);


            // Link ABI to Summary.
            Entity updateAbi = new Entity(AbiTable, abi.Id);
            updateAbi[SummaryLookupField] = new EntityReference(SummaryTable, summaryId);

            service.Update(updateAbi);


            tracing.Trace("ABI linked to Agreement Asset Pricing Summary. ABI={0}, Summary={1}", abi.Id, summaryId);
            tracing.Trace("EnsureAgreementAssetPricingSummary ABI processing COMPLETED.");
        }


        // =========================================================
        // ENSURE SUMMARY
        //
        // Central reusable method used by both:
        //
        // N:N Associate
        // ABI Create
        //
        // Returns the existing Summary ID or creates a new one.
        // =========================================================

        private static Guid EnsureSummary(IOrganizationService service, EntityReference agreement, EntityReference customerAsset, ITracingService tracing)
        {
            Entity existingSummary = FindSummary(service, agreement.Id, customerAsset.Id);

            if (existingSummary != null)
            {
                tracing.Trace("Existing Agreement Asset Pricing Summary found. SummaryId={0}", existingSummary.Id);
                return existingSummary.Id;
            }


            return CreateSummary(service, agreement, customerAsset, tracing);
        }


        // =========================================================
        // FIND EXISTING SUMMARY
        //
        // Business rule:
        // One active Summary per Agreement + Customer Asset.
        // =========================================================

        private static Entity FindSummary(IOrganizationService service, Guid agreementId, Guid customerAssetId)
        {
            QueryExpression query = new QueryExpression(SummaryTable)
            {
                ColumnSet = new ColumnSet(SummaryNameField),
                TopCount = 2
            };

            query.Criteria.AddCondition(SummaryAgreementField, ConditionOperator.Equal, agreementId);
            query.Criteria.AddCondition(SummaryCustomerAssetField, ConditionOperator.Equal, customerAssetId);
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            EntityCollection results = service.RetrieveMultiple(query);

            if (results.Entities.Count == 0) return null;

            if (results.Entities.Count > 1)
            {
                throw new InvalidPluginExecutionException("Multiple Agreement Asset Pricing Summary records were found for the same Agreement and Customer Asset.");
            }

            return results.Entities[0];
        }


        // =========================================================
        // CREATE SUMMARY
        // =========================================================

        private static Guid CreateSummary(IOrganizationService service, EntityReference agreement, EntityReference customerAsset, ITracingService tracing)
        {
            string agreementName = GetRecordName(service, AgreementTable, agreement.Id, AgreementNameField);
            string assetName = GetRecordName(service, CustomerAssetTable, customerAsset.Id, CustomerAssetNameField);

            Entity summary = new Entity(SummaryTable);

            summary[SummaryNameField] = agreementName + " - " + assetName;
            summary[SummaryAgreementField] = agreement;
            summary[SummaryCustomerAssetField] = customerAsset;

            Guid summaryId = service.Create(summary);

            tracing.Trace("Agreement Asset Pricing Summary created. SummaryId={0}, Agreement={1}, CustomerAsset={2}", summaryId, agreement.Id, customerAsset.Id);

            return summaryId;
        }


        // =========================================================
        // GET RECORD NAME
        // =========================================================

        private static string GetRecordName(IOrganizationService service, string tableName, Guid recordId, string nameField)
        {
            Entity record = service.Retrieve(tableName, recordId, new ColumnSet(nameField));

            return record.GetAttributeValue<string>(nameField) ?? recordId.ToString();
        }
    }
}