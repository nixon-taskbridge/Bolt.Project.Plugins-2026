using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace taskbridge.BayCity.FieldService
{
    /// <summary>
    /// Automatically creates a Minor Agreement Booking Incident
    /// when a Major Agreement Booking Incident is created.
    ///
    /// Registration:
    /// Entity  : msdyn_agreementbookingincident
    /// Message : Create
    /// Stage   : PostOperation
    /// Mode    : Synchronous
    /// </summary>
    public class AutoCreateMinorAgreementBookingIncident : IPlugin
    {
        // Tables
        private const string AbiTable = "msdyn_agreementbookingincident";
        private const string AbsTable = "msdyn_agreementbookingsetup";
        private const string IncidentTypeTable = "msdyn_incidenttype";
        private const string AssetTable = "msdyn_customerasset";

        // ABI fields
        private const string AgreementField = "msdyn_agreement";
        private const string BookingSetupField = "msdyn_agreementbookingsetup";
        private const string CustomerAssetField = "msdyn_customerasset";
        private const string IncidentTypeField = "msdyn_incidenttype";
        private const string FunctionalLocationField = "msdyn_functionallocation";

        private const string ServiceField = "tb_service"; //PM, KD, LoadBank
        private const string ServiceTypeField = "tb_servicetype"; //Major, Minor
        private const string ServiceDurationField = "tb_serviceduration"; //1 yr, 2yr, etc..
        private const string ServiceFrequencyField = "tb_servicefrequency"; //Annual,semi-annual,Quarterly,Monbthly,weekly
        private const string ManufacturerField = "tb_manufacturer";
        private const string KwField = "tb_kwsize";
        private const string FuelTypeField = "tb_fueltype";
        private const string MilesField = "tb_miles";

        // Booking Setup fields
        private const string AbsAgreementField = "msdyn_agreement";
        private const string GeneratorSlotField = "tb_generatorslot";
        private const string AbsWorkOrderTypeField = "msdyn_workordertype";

        // Customer Asset fields
        private const string AssetManufacturerField = "tb_equipmentmanufacturer";
        private const string AssetKwField = "tb_kwsize";
        private const string AssetFuelField = "tb_fueltype";

        // Incident Type fields
        private const string IncidentTypeNameField = "msdyn_name";
        private const string MinKwField = "tb_minkw";
        private const string MaxKwField = "tb_maxkw";

        // Service Type Choice values
        private const int Major = 126700000;
        private const int Minor = 126700001;

        // Minor Work Order Type
        private static readonly Guid MinorWorkOrderTypeId = new Guid("98c17254-df6d-f111-ab0c-000d3a1a4e70");


        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            try
            {
                tracing.Trace("AutoCreateMinorABI START. Message={0}, Stage={1}, Depth={2}", context.MessageName, context.Stage, context.Depth);

                // Create / PostOperation only.
                if (!context.MessageName.Equals("Create", StringComparison.OrdinalIgnoreCase) || context.PrimaryEntityName != AbiTable || context.Stage != 40)
                    return;

                // Retrieve the ABI that was just created.
                Entity majorAbi = service.Retrieve(
                    AbiTable,
                    context.PrimaryEntityId,
                    new ColumnSet(
                        AgreementField,
                        BookingSetupField,
                        CustomerAssetField,
                        FunctionalLocationField,
                        ServiceField,
                        ServiceTypeField,
                        ServiceDurationField,
                        ServiceFrequencyField,
                        ManufacturerField,
                        KwField,
                        FuelTypeField,
                        MilesField));

                // Only Major ABI should create Minor ABI.
                int? serviceType = majorAbi.GetAttributeValue<OptionSetValue>(ServiceTypeField)?.Value;

                if (serviceType != Major)
                {
                    tracing.Trace("ABI is not Major. Exiting.");
                    return;
                }

                EntityReference agreement = majorAbi.GetAttributeValue<EntityReference>(AgreementField);
                EntityReference majorAbs = majorAbi.GetAttributeValue<EntityReference>(BookingSetupField);
                EntityReference asset = majorAbi.GetAttributeValue<EntityReference>(CustomerAssetField);

                if (agreement == null || majorAbs == null || asset == null)
                    throw new InvalidPluginExecutionException("Agreement, Booking Setup and Customer Asset are required.");

                // Get Generator Slot from Major Booking Setup.
                Entity majorSetup = service.Retrieve(AbsTable, majorAbs.Id, new ColumnSet(GeneratorSlotField));
                object generatorSlot = GetValue(majorSetup, GeneratorSlotField);

                if (generatorSlot == null)
                    throw new InvalidPluginExecutionException("Generator Slot is missing on the Major Booking Setup.");

                tracing.Trace("Generator Slot={0}", Normalize(generatorSlot));

                // Find Minor Booking Setup with same Agreement + Generator Slot.
                Entity minorAbs = FindMinorBookingSetup(service, agreement.Id, generatorSlot);

                // Annual agreements may not have a Minor setup.
                if (minorAbs == null)
                {
                    tracing.Trace("No Minor Booking Setup found. Exiting.");
                    return;
                }


                // Get values used to find Minor Incident Type.
                object kwValue = GetValue(majorAbi, KwField);
                object fuelType = GetValue(majorAbi, FuelTypeField);
                object serviceName = GetValue(majorAbi, ServiceField);
                object miles = GetValue(majorAbi, MilesField);
                object manufacturer = GetValue(majorAbi, ManufacturerField);

                if (serviceName == null)
                    throw new InvalidPluginExecutionException("Service is missing.");

                // Prevent duplicate Minor ABI.
                if (MinorAbiExists(service, agreement.Id, asset.Id, minorAbs.Id,serviceName))
                {
                    tracing.Trace("Minor ABI already exists. Exiting.");
                    return;
                }


                // Fall back to Customer Asset if KW/Fuel/Manufacturer are missing.
                if (kwValue == null || fuelType == null || manufacturer == null)
                {
                    Entity assetRecord = service.Retrieve(AssetTable, asset.Id, new ColumnSet(AssetKwField, AssetFuelField, AssetManufacturerField));

                    if (kwValue == null) kwValue = GetValue(assetRecord, AssetKwField);
                    if (fuelType == null) fuelType = GetValue(assetRecord, AssetFuelField);
                    if (manufacturer == null) manufacturer = GetValue(assetRecord, AssetManufacturerField);
                }

                if (kwValue == null) throw new InvalidPluginExecutionException("KW Size is missing.");
                if (fuelType == null) throw new InvalidPluginExecutionException("Fuel Type is missing.");
                if (miles == null) throw new InvalidPluginExecutionException("Miles is missing.");

                // KW fields are Dataverse Whole Number fields, so use Int32.
                int kw = Convert.ToInt32(Normalize(kwValue)); ;

                // Find Minor Incident Type using Service Type + KW + Fuel + Miles.
                // Manufacturer intentionally does not participate in matching.
                Entity minorIncidentType = FindMinorIncidentType(service, kw, fuelType, miles, serviceName);

                if (minorIncidentType == null)
                    throw new InvalidPluginExecutionException("No matching Minor Incident Type found for the selected KW, Fuel Type and Miles.");

                tracing.Trace("Minor Incident Type={0}", minorIncidentType.Id);

                // Create Minor ABI.
                Entity minorAbi = new Entity(AbiTable);
                minorAbi[AgreementField] = agreement;
                minorAbi[BookingSetupField] = new EntityReference(AbsTable, minorAbs.Id);
                minorAbi[CustomerAssetField] = asset;
                minorAbi[IncidentTypeField] = new EntityReference(IncidentTypeTable, minorIncidentType.Id);
                minorAbi[ServiceTypeField] = new OptionSetValue(Minor);
                

                // Copy values from Major ABI.
                Copy(majorAbi, minorAbi, ServiceDurationField);
                Copy(majorAbi, minorAbi, ServiceFrequencyField);
                Copy(majorAbi, minorAbi, KwField);
                Copy(majorAbi, minorAbi, FuelTypeField);
                Copy(majorAbi, minorAbi, MilesField);
                Copy(majorAbi, minorAbi, FunctionalLocationField);
                Copy(majorAbi, minorAbi, ServiceField);

                // Manufacturer is copied only for reference.
                if (manufacturer != null)
                    minorAbi[ManufacturerField] = manufacturer;

                Guid minorAbiId = service.Create(minorAbi);

                tracing.Trace("Minor ABI created successfully. ID={0}", minorAbiId);
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                tracing.Trace("AutoCreateMinorABI ERROR: {0}", ex);
                throw new InvalidPluginExecutionException("Error automatically creating Minor Agreement Booking Incident.", ex);
            }
        }

         // FIND MINOR BOOKING SETUP
        // Same Agreement + Generator Slot + Minor Work Order Type

        private static Entity FindMinorBookingSetup(IOrganizationService service, Guid agreementId, object generatorSlot)
        {
            var query = new QueryExpression(AbsTable)
            {
                ColumnSet = new ColumnSet(GeneratorSlotField, AbsWorkOrderTypeField),
                TopCount = 2
            };

            query.Criteria.AddCondition(AbsAgreementField, ConditionOperator.Equal, agreementId);
            query.Criteria.AddCondition(GeneratorSlotField, ConditionOperator.Equal, Normalize(generatorSlot));
            query.Criteria.AddCondition(AbsWorkOrderTypeField, ConditionOperator.Equal, MinorWorkOrderTypeId);
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            EntityCollection results = service.RetrieveMultiple(query);

            if (results.Entities.Count == 0)
                return null;

            if (results.Entities.Count > 1)
                throw new InvalidPluginExecutionException("Multiple Minor Booking Setups were found for the same Generator Slot.");

            return results.Entities[0];
        }

    
        // FIND MINOR INCIDENT TYPE
        // Service Type + KW Range + Fuel Type + Miles
        // Manufacturer is intentionally ignored.
  

        private static Entity FindMinorIncidentType(IOrganizationService service, int kw, object fuelType, object miles,object serviceName)
        {
            var query = new QueryExpression(IncidentTypeTable)
            {
                ColumnSet = new ColumnSet(IncidentTypeNameField),
                TopCount = 2
            };

            query.Criteria.AddCondition(ServiceTypeField, ConditionOperator.Equal, Minor);
            query.Criteria.AddCondition(MinKwField, ConditionOperator.LessEqual, kw);
            query.Criteria.AddCondition(MaxKwField, ConditionOperator.GreaterEqual, kw);
            query.Criteria.AddCondition(FuelTypeField, ConditionOperator.Equal, Normalize(fuelType));
            query.Criteria.AddCondition(MilesField, ConditionOperator.Equal, Normalize(miles));
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
            query.Criteria.AddCondition(ServiceField, ConditionOperator.Equal, Normalize(serviceName));

            EntityCollection results = service.RetrieveMultiple(query);

            if (results.Entities.Count == 0)
                return null;

            if (results.Entities.Count > 1)
                throw new InvalidPluginExecutionException("Multiple matching Minor Incident Types found. Check Service Type, KW, Fuel Type and Miles configuration.");

            return results.Entities[0];
        }


        // DUPLICATE CHECK      

        private static bool MinorAbiExists(IOrganizationService service, Guid agreementId, Guid assetId, Guid minorAbsId, object serviceName)
        {
            var query = new QueryExpression(AbiTable)
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1
            };

            query.Criteria.AddCondition(AgreementField, ConditionOperator.Equal, agreementId);
            query.Criteria.AddCondition(CustomerAssetField, ConditionOperator.Equal, assetId);
            query.Criteria.AddCondition(BookingSetupField, ConditionOperator.Equal, minorAbsId);
            query.Criteria.AddCondition(ServiceTypeField, ConditionOperator.Equal, Minor);
            query.Criteria.AddCondition(ServiceField, ConditionOperator.Equal, Normalize(serviceName));
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            return service.RetrieveMultiple(query).Entities.Count > 0;
        }


        // HELPERS  

        private static object GetValue(Entity entity, string field)
        {
            return entity != null && entity.Contains(field) ? entity[field] : null;
        }


        private static object Normalize(object value)
        {
            if (value is OptionSetValue option) return option.Value;
            if (value is EntityReference reference) return reference.Id;
            if (value is Money money) return money.Value;

            return value;
        }


        private static void Copy(Entity source, Entity target, string field)
        {
            if (source.Contains(field) && source[field] != null)
                target[field] = source[field];
        }
    }
}